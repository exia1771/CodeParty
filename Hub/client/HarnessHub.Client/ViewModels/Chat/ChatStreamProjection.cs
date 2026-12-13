using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.ViewModels.Background;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.ViewModels.Overview.Work;
using HarnessHub.Contracts.Receivers;

namespace HarnessHub.Client.ViewModels.Chat;

/// <summary>
/// Chat-only arrangement. Public messages stay in their original timeline and
/// thread collections. Activity, native replies and attributed messages share a
/// display root without changing wire parents or snapshot evidence.
/// </summary>
public sealed class ChatStreamProjection : IDisposable
{
    public const int DefaultCollapsedPreviewCount = 0;

    private sealed class ChatItemCollection : ObservableCollection<ChatItemViewModel>, ChatScroll.IScrollAnchorPolicy
    {
        public bool SuppressInsertHold { get; set; }
    }

    private sealed class RoundBucket(string key, FriendTurnAttribution attribution)
    {
        public string Key { get; } = key;
        public FriendTurnAttribution Attribution { get; set; } = attribution;
        public bool IsLive { get; set; }
        public ChatActivitySnapshotView? Snapshot { get; set; }
        public List<MessageItemViewModel> Messages { get; } = [];
        public List<InteractionCardViewModel> PendingCards { get; } = [];
        public List<BackgroundTaskItemViewModel> BackgroundTasks { get; } = [];
        public List<TimelineActivityView> TimelineActivities { get; } = [];
    }

    private readonly GroupViewModel group;
    private readonly ChatItemCollection items = [];
    private readonly Dictionary<string, FriendActivityBubbleViewModel> bubblesByKey = new(StringComparer.Ordinal);
    private Dictionary<Guid, MessageItemViewModel> displayParents = [];
    private readonly Dictionary<Guid, Guid> unloadedParents = [];
    internal event Action? DisplayParentsChanged;
    private readonly List<(MessageItemViewModel Root, int Start, int End)> expandedThreads = [];
    private readonly Dictionary<MemberViewModel, (string? Action, bool Working, bool Turn)> liveState = [];
    private readonly Dictionary<Guid, (string Action, DateTimeOffset? Started)> lastLiveActions = [];
    private long nextBubbleOrder;
    private readonly Dictionary<MessageItemViewModel, FlatThreadBarViewModel> threadBarsByRoot = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<ApprovalRunViewModel, ApprovalRunViewModel> filteredRuns = [];
    private readonly HashSet<InteractionCardViewModel> observedCards = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<MessageItemViewModel> observedRoots = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<ThreadViewModel> observedThreads = new(ReferenceEqualityComparer.Instance);

    private Guid? trackedBranchId;
    private bool rebuilding;
    private bool pendingRebuild;
    private bool activityRowsChanged;
    private bool disposed;

    public ChatStreamProjection(GroupViewModel group)
    {
        this.group = group;
        trackedBranchId = CurrentBranchId();

        group.TimelineItems.CollectionChanged += OnSourceCollectionChanged;
        group.Items.CollectionChanged += OnSourceCollectionChanged;
        group.Activity.AllRows.CollectionChanged += OnActivityRowsChanged;
        group.Activity.PropertyChanged += OnActivityChanged;
        group.Work.Changed += OnWorkChanged;
        group.Background.PropertyChanged += OnBackgroundPropertyChanged;
        group.PropertyChanged += OnGroupPropertyChanged;
        group.ViewedBranchChanged += OnViewedBranchChanged;
        group.WorkspaceFailuresChanged += OnWorkspaceFailuresChanged;

        Rebuild();
    }

    public ObservableCollection<ChatItemViewModel> Items => items;

    public IReadOnlyCollection<FriendActivityBubbleViewModel> ActiveBubbles => bubblesByKey.Values;

    internal IReadOnlyList<(MessageItemViewModel Root, int Start, int End)> ExpandedThreads => expandedThreads;

    internal MessageItemViewModel? DisplayParent(Guid messageId) => displayParents.GetValueOrDefault(messageId);
    internal FlatThreadBarViewModel? ThreadBar(MessageItemViewModel root) => threadBarsByRoot.GetValueOrDefault(root);

    internal Guid? UnloadedDisplayParent(Guid messageId) =>
        unloadedParents.TryGetValue(messageId, out var parent) ? parent : null;

    internal bool ToggleLocalThread(MessageItemViewModel root)
    {
        if (root.InlineThread is not null || !threadBarsByRoot.TryGetValue(root, out var bar)
            || (!bar.IsExpanded && root.HasThread && group.ThreadOpener is not null)) return false;
        bar.LocallyExpanded = !bar.LocallyExpanded;
        Rebuild();
        return true;
    }

    // Explicit navigation only. Visibility probes must never open a folded conversation.
    internal void ExpandForNavigation(Guid messageId)
    {
        var path = new Stack<MessageItemViewModel>();
        while (displayParents.TryGetValue(messageId, out var root))
        {
            path.Push(root);
            if (root.MessageId is not { } parentId) break;
            messageId = parentId;
        }
        foreach (var root in path)
        {
            if (root.InlineThread is not null)
                root.IsThreadFolded = false;
            else if (threadBarsByRoot.TryGetValue(root, out var bar) && !bar.IsExpanded)
            {
                bar.LocallyExpanded = true;
                Rebuild();
            }
        }
    }

    /// <summary>Re-evaluates the projection (e.g. after explicit backend turn attribution updates).</summary>
    public void Refresh() => Rebuild();

    // A revision of an already attributed tool need not re-project history. Match by
    // exact old DTO so a missed page, detached feed or new activity takes the full path.
    internal void RefreshActivities(IReadOnlyDictionary<TimelineActivityView, TimelineActivityView>? revisions)
    {
        if (disposed) return;
        if (rebuilding || revisions is not { Count: > 0 } || CurrentBranchId() != trackedBranchId
            || group.TurnAnchorResolver != group.DefaultTurnAnchorResolver)
        {
            Rebuild();
            return;
        }

        var affected = new List<FriendActivityBubbleViewModel>();
        var matched = 0;
        foreach (var bubble in bubblesByKey.Values)
        {
            if (bubble.IsHistoricalSnapshot) continue;
            if (bubble.ActionId is null || DefaultFriendTurnAnchorResolver.ActiveActionOf(group, bubble.Member) != bubble.ActionId)
            {
                Rebuild();
                return;
            }
            if (bubble.AttributedTimelineActivities.Count == 0) continue;
            var count = bubble.AttributedTimelineActivities.Count(revisions.ContainsKey);
            if (count == 0) continue;
            matched += count;
            affected.Add(bubble);
        }
        if (matched != revisions.Count)
        {
            Rebuild();
            return;
        }

        foreach (var bubble in affected) bubble.RefreshTools(revisions);
    }

    /// <summary>
    /// Drops retained pre-snapshot bubbles when the shown branch's history is cleared. The normal
    /// stale-evidence cleanup would otherwise keep the frozen old round because its anchor and
    /// attribution are cleared outside this projection.
    /// </summary>
    public void ResetForHistoryClear()
    {
        ResetBranchState();
        Rebuild();
    }

    /// <summary>
    /// Resolves a message ID to the visible chat-stream item (either directly in the stream or hosted
    /// inside an anchored friend activity bubble / historical snapshot, selecting that entry if needed).
    /// </summary>
    public ChatItemViewModel? ResolveDisplayItem(Guid messageId)
    {
        if (messageId == Guid.Empty) return null;

        foreach (var item in items)
        {
            switch (item)
            {
                case MessageItemViewModel msg when msg.MessageId == messageId:
                    return msg;
                case InteractionCardViewModel card when card.MessageId == messageId:
                    return card;
                case DecisionCardViewModel card when card.MessageId == messageId:
                    return card;
                case ApprovalRunViewModel run when run.Cards.Any(card => card.MessageId == messageId):
                    run.Expand();
                    return run;
                case FriendActivityBubbleViewModel bubble when bubble.CurrentMessage?.MessageId == messageId
                    || bubble.CurrentHistoryCard?.MessageId == messageId
                    || bubble.PendingInteractions.Any(card => card.MessageId == messageId):
                    return bubble;
            }
        }

        foreach (var bubble in bubblesByKey.Values)
        {
            if (items.Contains(bubble) && bubble.SelectMessageById(messageId))
                return bubble;
        }

        return null;
    }

    private Guid? CurrentBranchId() =>
        group.Branches is { IsSupported: true } branches ? branches.ViewedBranchId : null;

    private void OnSourceCollectionChanged(object? sender, NotifyCollectionChangedEventArgs args)
    {
        // ApprovalRuns already mirrored ordinary appends into TimelineItems synchronously.
        // An approval can instead join an existing run without changing the timeline.
        if (ReferenceEquals(sender, group.Items) && args.Action == NotifyCollectionChangedAction.Add
            && args.NewItems is [MessageItemViewModel] && args.NewStartingIndex == group.Items.Count - 1) return;
        Rebuild();
    }

    // ActivityBar publishes HasRows after synchronizing the entire roster, including removals.
    private void OnActivityRowsChanged(object? sender, NotifyCollectionChangedEventArgs args) => activityRowsChanged = true;
    private (string? Action, bool Working, bool Turn) StateOf(MemberViewModel member, ActivityRowViewModel? row) =>
        (DefaultFriendTurnAnchorResolver.ActiveActionOf(group, member),
            !member.Receiver.IsCurrentTurnEnded && !member.Receiver.IsStopped
                && (member.Receiver.IsResponding || member.Receiver.IsRetrying
                    || (!member.Receiver.HasReport && row?.IsWorking == true)),
            row?.HasTurn == true || row?.HasWorkspaceWarning == true);

    private void OnActivityChanged(object? sender, PropertyChangedEventArgs args)
    {
        // Rows can change rounds without being added, removed or reordered.
        if (args.PropertyName != nameof(ActivityBarViewModel.HasRows)) return;
        if (activityRowsChanged)
        {
            activityRowsChanged = false;
            Rebuild();
            return;
        }
        foreach (var row in group.Activity.AllRows)
            if (row.Member is { } member && liveState.GetValueOrDefault(member) != StateOf(member, row))
            {
                Rebuild();
                return;
            }
    }

    private void OnWorkChanged(WorkChange change) => Rebuild();
    private void OnBackgroundPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        // One completed page publishes Items after updating counters and the panel's filtered list.
        if (args.PropertyName is nameof(BackgroundTasksViewModel.Items) or null or "") Rebuild();
    }
    private void OnWorkspaceFailuresChanged() => Rebuild();

    private void OnGroupPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(GroupViewModel.Members) or nameof(GroupViewModel.DirectFriend)
            or nameof(GroupViewModel.Thread) or nameof(GroupViewModel.TurnAnchorResolver)
            or nameof(GroupViewModel.UserCallName) or nameof(GroupViewModel.MentionMembers) or null or "")
        {
            Rebuild();
        }
    }

    private void OnViewedBranchChanged()
    {
        var nextBranch = CurrentBranchId();
        if (nextBranch == trackedBranchId) return;
        trackedBranchId = nextBranch;
        ResetBranchState();
        Rebuild();
    }

    private void ResetBranchState()
    {
        foreach (var bubble in bubblesByKey.Values) bubble.Detach();
        bubblesByKey.Clear();
        displayParents.Clear();
        unloadedParents.Clear();
        expandedThreads.Clear();
        liveState.Clear();
        lastLiveActions.Clear();
        nextBubbleOrder = 0;
        threadBarsByRoot.Clear();
        filteredRuns.Clear();
    }

    private void SyncObservations()
    {
        var currentCards = new HashSet<InteractionCardViewModel>(group.Items.OfType<InteractionCardViewModel>(), ReferenceEqualityComparer.Instance);
        foreach (var stale in observedCards.Where(card => !currentCards.Contains(card)).ToArray())
        {
            stale.PropertyChanged -= OnCardPropertyChanged;
            observedCards.Remove(stale);
        }
        foreach (var card in currentCards)
        {
            if (observedCards.Add(card))
                card.PropertyChanged += OnCardPropertyChanged;
        }

        var currentThreads = new HashSet<ThreadViewModel>(DefaultFriendTurnAnchorResolver.EnumerateThreads(group), ReferenceEqualityComparer.Instance);
        var currentRoots = new HashSet<MessageItemViewModel>(group.Items.OfType<MessageItemViewModel>(), ReferenceEqualityComparer.Instance);
        foreach (var thread in currentThreads) currentRoots.UnionWith(thread.Replies.OfType<MessageItemViewModel>());
        foreach (var stale in observedRoots.Where(root => !currentRoots.Contains(root)).ToArray())
        {
            stale.PropertyChanged -= OnRootPropertyChanged;
            observedRoots.Remove(stale);
        }
        foreach (var root in currentRoots)
        {
            if (observedRoots.Add(root))
                root.PropertyChanged += OnRootPropertyChanged;
        }

        foreach (var stale in observedThreads.Where(thread => !currentThreads.Contains(thread)).ToArray())
        {
            stale.Replies.CollectionChanged -= OnThreadRepliesChanged;
            stale.PropertyChanged -= OnThreadPropertyChanged;
            observedThreads.Remove(stale);
        }
        foreach (var thread in currentThreads)
        {
            if (observedThreads.Add(thread))
            {
                thread.Replies.CollectionChanged += OnThreadRepliesChanged;
                thread.PropertyChanged += OnThreadPropertyChanged;
            }
        }
    }

    private void OnCardPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(InteractionCardViewModel.IsPending)
            or nameof(InteractionCardViewModel.IsBusy) or nameof(InteractionCardViewModel.Error)
            or nameof(InteractionCardViewModel.IsAnswered)
            or nameof(InteractionCardViewModel.IsClosed)
            or nameof(InteractionCardViewModel.IsLoaded)
            or null or "")
        {
            Rebuild();
        }
    }

    private void OnRootPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(MessageItemViewModel.IsThreadFolded)
            or nameof(MessageItemViewModel.ChatTime)
            or nameof(MessageItemViewModel.ReplyCount)
            or nameof(MessageItemViewModel.NewReplyCount)
            or nameof(MessageItemViewModel.InlineThread)
            or null or "")
        {
            Rebuild();
        }
    }

    private void OnThreadRepliesChanged(object? sender, NotifyCollectionChangedEventArgs args) => Rebuild();

    private void OnThreadPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(ThreadViewModel.IsLoading) or nameof(ThreadViewModel.Error)
            or nameof(ThreadViewModel.Root) or null or "")
            Rebuild();
    }

    private void Rebuild()
    {
        if (disposed) return;
        if (rebuilding)
        {
            pendingRebuild = true;
            return;
        }

        rebuilding = true;
        try
        {
            do
            {
                pendingRebuild = false;
                RebuildCore();
            }
            while (pendingRebuild && !disposed);
        }
        finally
        {
            rebuilding = false;
        }
    }

    private void RebuildCore()
    {
        var currentBranch = CurrentBranchId();
        if (currentBranch != trackedBranchId)
        {
            trackedBranchId = currentBranch;
            ResetBranchState();
        }

        SyncObservations();

        // 1. Build full message index (for direct ReplyToMessageId -> RepliesToMe resolution)
        //    and thread lookup maps (so reply-only bubbles stay scoped to their thread).
        var messageIndex = new Dictionary<Guid, MessageItemViewModel>();
        var threadByReply = new Dictionary<MessageItemViewModel, ThreadViewModel>(ReferenceEqualityComparer.Instance);
        foreach (var item in group.Items.OfType<MessageItemViewModel>())
        {
            if (item.MessageId is { } id) messageIndex[id] = item;
        }
        foreach (var thread in DefaultFriendTurnAnchorResolver.EnumerateThreads(group))
        {
            if (thread.Root.MessageId is { } rootId)
            {
                messageIndex.TryAdd(rootId, thread.Root);
            }
            foreach (var reply in thread.Replies.OfType<MessageItemViewModel>())
            {
                threadByReply.TryAdd(reply, thread);
                if (reply.MessageId is { } replyId) messageIndex[replyId] = reply;
            }
        }

        // 2. Gather conversation members + any authors present in messages/cards.
        var membersByKey = new Dictionary<string, MemberViewModel>(StringComparer.Ordinal);
        var memberOrder = new List<string>();
        void RegisterMember(MemberViewModel? member)
        {
            if (member is null) return;
            var key = ActivityBarViewModel.MemberKey(member);
            if (membersByKey.TryAdd(key, member))
                memberOrder.Add(key);
        }

        foreach (var member in group.Members) RegisterMember(member);
        if (group.IsDirect) RegisterMember(group.DirectFriend);

        // 3. Collect all friend messages chronologically (top-level + loaded thread replies), deduplicated.
        var friendMessagesByKey = new Dictionary<string, List<MessageItemViewModel>>(StringComparer.Ordinal);
        var seenMessageRefs = new HashSet<MessageItemViewModel>(ReferenceEqualityComparer.Instance);
        var seenMessageIds = new HashSet<Guid>();
        void AddFriendMessage(MessageItemViewModel msg)
        {
            if (msg.IsMine || msg.Author is null) return;
            if (!seenMessageRefs.Add(msg)) return;
            if (msg.MessageId is { } id && !seenMessageIds.Add(id)) return;
            RegisterMember(msg.Author);
            var key = ActivityBarViewModel.MemberKey(msg.Author);
            if (!friendMessagesByKey.TryGetValue(key, out var list))
                friendMessagesByKey[key] = list = [];
            list.Add(msg);
        }

        foreach (var msg in group.Items.OfType<MessageItemViewModel>()) AddFriendMessage(msg);
        foreach (var thread in DefaultFriendTurnAnchorResolver.EnumerateThreads(group))
        {
            foreach (var reply in thread.Replies.OfType<MessageItemViewModel>())
                AddFriendMessage(reply);
        }
        foreach (var list in friendMessagesByKey.Values)
            list.Sort((a, b) => a.ChatTime.CompareTo(b.ChatTime));

        var resolver = group.TurnAnchorResolver;
        var historyByRound = new Dictionary<(Guid Member, string Action), List<InteractionCardViewModel>>();
        var threadOwners = group.InlineThreads.Select(thread => thread.TimelineRoot)
            .OfType<ApprovalRunViewModel>().SelectMany(run => run.Cards).ToHashSet();
        var pendingByKey = new Dictionary<string, List<InteractionCardViewModel>>(StringComparer.Ordinal);
        foreach (var card in group.Items.OfType<InteractionCardViewModel>())
        {
            if (card.Requester is null) continue;
            if (!card.IsPending)
            {
                // Never hide actionable controls, failures or a card that owns a thread.
                if (!(card.IsAnswered || card.IsClosed) || card.IsBusy || card.Error is not null
                    || card.IsDeliveryProblem || card.ShowsRevokeOperationAction || card.HasApprovalSessionNotice
                    || card.IsResetConfirmationVisible || card.CardThreadRoots is { Count: > 0 } || threadOwners.Contains(card)
                    || resolver.ResolveMessageAttribution(group, card.MessageId, messageIndex) is not
                        { IsConfirmed: true, ActionId: { Length: > 0 } action, MembershipId: { } member }
                    || member != card.Requester.MembershipId) continue;
                if (!historyByRound.TryGetValue((member, action), out var history))
                    historyByRound[(member, action)] = history = [];
                history.Add(card);
                continue;
            }
            RegisterMember(card.Requester);
            var key = ActivityBarViewModel.MemberKey(card.Requester);
            if (!pendingByKey.TryGetValue(key, out var list)) pendingByKey[key] = list = [];
            list.Add(card);
        }

        // 5. Index live ActivityRowViewModel per member key.
        var activityByKey = new Dictionary<string, ActivityRowViewModel>(StringComparer.Ordinal);
        foreach (var row in group.Activity.AllRows)
        {
            activityByKey[row.Key] = row;
            if (row.Member is not null) RegisterMember(row.Member);
        }

        // 5b. Gather official durable snapshots (from GetChatActivitySnapshotsAsync) and attributed timeline activities
        //     per member key (matching MembershipId first, then AgentId).
        string? ResolveMemberKey(Guid membershipId, Guid agentId)
        {
            if (membershipId != Guid.Empty)
            {
                foreach (var (key, m) in membersByKey)
                {
                    if (m.MembershipId == membershipId) return key;
                }
            }
            if (agentId != Guid.Empty)
            {
                foreach (var (key, m) in membersByKey)
                {
                    if (m.AgentId == agentId) return key;
                }
            }
            return null;
        }

        var snapshotsByMember = new Dictionary<string, List<ChatActivitySnapshotView>>(StringComparer.Ordinal);
        foreach (var snapshot in resolver.GetSnapshots(group))
        {
            if (snapshot?.Attribution is not { } sa) continue;
            if (ResolveMemberKey(sa.MembershipId, sa.AgentId) is not { } mk) continue;
            if (!snapshotsByMember.TryGetValue(mk, out var list))
                snapshotsByMember[mk] = list = [];
            list.Add(snapshot);
        }

        var activitiesByMember = new Dictionary<string, List<(TimelineActivityView Activity, FriendTurnAttribution Attribution)>>(StringComparer.Ordinal);
        if (group.TimelineActivities is { Items.Count: > 0 } activityFeed)
        {
            foreach (var row in activityFeed.Items)
            {
                var act = row.View;
                var aa = resolver.ResolveActivityAttribution(group, act, messageIndex);
                if (aa is null) continue;
                var mk = ResolveMemberKey(aa.MembershipId ?? act.MembershipId, aa.AgentId ?? act.AgentId);
                if (mk is null) continue;
                if (!activitiesByMember.TryGetValue(mk, out var list))
                    activitiesByMember[mk] = list = [];
                list.Add((act, aa));
            }
        }

        // 6. Partition evidence by member and round, independent of display position.
        var activeBubbleKeys = new HashSet<string>(StringComparer.Ordinal);
        var bubblesByReply = new Dictionary<Guid, List<FriendActivityBubbleViewModel>>();
        var messageAnchors = new Dictionary<MessageItemViewModel, Guid>();
        unloadedParents.Clear();
        var hostedCards = new HashSet<InteractionCardViewModel>(ReferenceEqualityComparer.Instance);
        var timedBubbles = new List<FriendActivityBubbleViewModel>();
        liveState.Clear();

        foreach (var memberKey in memberOrder)
        {
            var member = membersByKey[memberKey];
            friendMessagesByKey.TryGetValue(memberKey, out var msgs);
            msgs ??= [];
            pendingByKey.TryGetValue(memberKey, out var pending);
            pending ??= [];
            snapshotsByMember.TryGetValue(memberKey, out var memberSnapshots);
            memberSnapshots ??= [];
            activitiesByMember.TryGetValue(memberKey, out var memberActivities);
            memberActivities ??= [];
            activityByKey.TryGetValue(memberKey, out var activityRow);
            var rawPlan = member.AgentId is { } agentId ? group.Work.FindPlan(agentId) : null;
            var allBgForMember = member.AgentId is { } bgAgentId
                ? group.Background.Items.Where(task => task.Owner.AgentId == bgAgentId).ToList()
                : [];

            var state = liveState[member] = StateOf(member, activityRow);
            var activeActionId = state.Action;
            var isActivelyWorking = state.Working || (activeActionId is not null
                && !member.Receiver.IsCurrentTurnEnded && !member.Receiver.IsStopped);

            var membership = member.MembershipId ?? Guid.Empty;
            if (isActivelyWorking && membership != Guid.Empty)
            {
                if (activeActionId is not null)
                    lastLiveActions[membership] = (activeActionId, member.Receiver.ActiveTurn?.StartedAt);
                else lastLiveActions.Remove(membership);
            }
            var isActiveInBranch = msgs.Count > 0
                || lastLiveActions.ContainsKey(membership)
                || member.Receiver.LastOutcome?.ActionId is not null
                || pending.Count > 0
                || isActivelyWorking
                || activityRow is { HasTurn: true } or { HasWorkspaceWarning: true } or { IsStopped: true } or { IsRecord: true }
                || rawPlan is not null
                || allBgForMember.Count > 0
                || memberSnapshots.Count > 0
                || memberActivities.Count > 0;

            if (!isActiveInBranch) continue;

            var liveAttribution = resolver.ResolveAnchor(group, member, msgs, pending, activityRow, messageIndex);
            string ActionKey(FriendTurnAttribution attribution) =>
                $"act:{memberKey}:{attribution.MembershipId ?? member.MembershipId:N}:{attribution.ActionId}";

            var liveRoundKey = !string.IsNullOrEmpty(liveAttribution.ActionId)
                ? ActionKey(liveAttribution)
                : DetermineLiveRoundKey(memberKey, liveAttribution, activeActionId, isActivelyWorking);

            var buckets = new Dictionary<string, RoundBucket>(StringComparer.Ordinal);
            var bucketOrder = new List<string>();
            RoundBucket GetOrCreate(string key, FriendTurnAttribution attr)
            {
                if (!buckets.TryGetValue(key, out var bucket))
                {
                    bucket = new RoundBucket(key, attr);
                    buckets[key] = bucket;
                    bucketOrder.Add(key);
                }
                else if (bucket.Attribution.AnchorRootMessageId is null && attr.AnchorRootMessageId is not null)
                {
                    bucket.Attribution = attr;
                }
                return bucket;
            }

            // A. Group confirmed attributed messages into their own per-round snapshot buckets.
            foreach (var msg in msgs)
            {
                var ma = resolver.ResolveMessageAttribution(group, msg, messageIndex);
                if (ma is { AnchorRootMessageId: { } rootId })
                {
                    var key = !string.IsNullOrEmpty(ma.ActionId)
                        ? ActionKey(ma)
                        : $"root:{memberKey}:{rootId:N}";
                    GetOrCreate(key, ma).Messages.Add(msg);
                }
                else if (ma is { ActionId: { Length: > 0 } })
                {
                    var key = ActionKey(ma);
                    GetOrCreate(key, ma).Messages.Add(msg);
                }
            }

            // B. Settled cards stay in the timeline, including grouped approval runs.
            var unattributedPending = new List<InteractionCardViewModel>();
            foreach (var card in pending)
            {
                var ca = resolver.ResolveMessageAttribution(group, card.MessageId, messageIndex);
                if (ca is { AnchorRootMessageId: { } cardRoot })
                {
                    var key = !string.IsNullOrEmpty(ca.ActionId)
                        ? ActionKey(ca)
                        : $"root:{memberKey}:{cardRoot:N}";
                    var bucket = GetOrCreate(key, ca);
                    bucket.PendingCards.Add(card);
                }
                else if (ca is { ActionId: { Length: > 0 } })
                {
                    var key = ActionKey(ca);
                    var bucket = GetOrCreate(key, ca);
                    bucket.PendingCards.Add(card);
                }
                else
                {
                    unattributedPending.Add(card);
                }
            }

            // C. Group attributed background tasks into their exact (branch, membership, session, task) round snapshot.
            var unattributedBg = new List<BackgroundTaskItemViewModel>();
            foreach (var task in allBgForMember)
            {
                var ta = resolver.ResolveBackgroundTaskAttribution(group, task, messageIndex);
                if (ta is { AnchorRootMessageId: { } bgRoot })
                {
                    var key = !string.IsNullOrEmpty(ta.ActionId)
                        ? ActionKey(ta)
                        : $"root:{memberKey}:{bgRoot:N}";
                    GetOrCreate(key, ta).BackgroundTasks.Add(task);
                }
                else if (ta is { ActionId: { Length: > 0 } })
                {
                    var key = ActionKey(ta);
                    GetOrCreate(key, ta).BackgroundTasks.Add(task);
                }
                else
                {
                    unattributedBg.Add(task);
                }
            }

            // C2. Attach official durable snapshots (deduplicated by exact branch+membership+action key;
            //     used for live details and exact plan attribution, including silent rounds).
            foreach (var snapshot in memberSnapshots)
            {
                var sa = resolver.ProjectAttribution(group, snapshot.Attribution, messageIndex);
                if (string.IsNullOrEmpty(sa.ActionId)) continue;
                var key = ActionKey(sa);
                var bucket = GetOrCreate(key, sa);
                bucket.Snapshot = snapshot;
                if (bucket.Attribution.AnchorRootMessageId is null && sa.AnchorRootMessageId is not null)
                    bucket.Attribution = sa;
                else if (bucket.Attribution.AnchorRootMessageId is null && bucket.Attribution.UnloadedAnchorMessageId is null && sa.UnloadedAnchorMessageId is not null)
                    bucket.Attribution = sa;
            }

            // C3. Attach attributed TimelineActivityView observations (tool/skill history) to their exact logical action bucket.
            foreach (var (activity, aa) in memberActivities)
            {
                if (string.IsNullOrEmpty(aa.ActionId)) continue;
                var key = ActionKey(aa);
                var bucket = GetOrCreate(key, aa);
                bucket.TimelineActivities.Add(activity);
            }

            // D. Live work and pending controls take priority over completed rounds.
            var hasLiveState = isActivelyWorking
                || unattributedPending.Count > 0
                || state.Turn
                || (rawPlan is { IsLastKnown: false } && member.Presence is Presence.Working or Presence.Waiting)
                || unattributedBg.Any(task => task.IsLiveRunning);

            if (liveRoundKey is not null)
            {
                var liveTargetHasPending = buckets.TryGetValue(liveRoundKey, out var existingLive) && existingLive.PendingCards.Count > 0;
                if (hasLiveState || liveTargetHasPending)
                {
                    var liveBucket = GetOrCreate(liveRoundKey, liveAttribution);
                    liveBucket.IsLive = true;
                    liveBucket.Attribution = liveAttribution;
                    if (unattributedPending.Count > 0)
                    {
                        liveBucket.PendingCards.AddRange(unattributedPending);
                        unattributedPending.Clear();
                    }
                    if (unattributedBg.Count > 0)
                    {
                        liveBucket.BackgroundTasks.AddRange(unattributedBg);
                        unattributedBg.Clear();
                    }
                }
            }

            if (unattributedPending.Count > 0 || unattributedBg.Any(task => task.IsLiveRunning)
                || (liveRoundKey is null && hasLiveState))
            {
                var other = GetOrCreate($"unattr:{memberKey}", new FriendTurnAttribution(null));
                other.IsLive = liveRoundKey is null;
                other.PendingCards.AddRange(unattributedPending);
                other.BackgroundTasks.AddRange(unattributedBg);
            }

            // Preserve one completed activity per friend. A turn may finish before
            // its snapshot arrives, even when it never produced a public message.
            string? retainedKey = null;
            var retainSilentRound = false;
            if (!hasLiveState && !buckets.Values.Any(bucket => bucket.IsLive))
            {
                var last = lastLiveActions.GetValueOrDefault(membership);
                var outcome = member.Receiver.LastOutcome;
                var lastAction = outcome?.ActionId is { } completed && (last.Action is null || outcome.At >= last.Started)
                    ? completed : last.Action;
                // An outcome can beat its attribution page. Only retain an unmapped
                // completion for the exact action seen live in this branch.
                retainSilentRound = outcome is { Outcome: ReceiverOutcomes.NoPublicReply }
                    && last.Action is not null && last.Action == outcome.ActionId;
                if (lastAction is not null && resolver is DefaultFriendTurnAnchorResolver known
                    && known.TryGetTurn(currentBranch ?? Guid.Empty, membership, lastAction, out var turn))
                {
                    var attribution = resolver.ProjectAttribution(group, turn, messageIndex);
                    retainedKey = GetOrCreate(ActionKey(attribution), attribution).Key;
                }
                else if (retainSilentRound)
                {
                    var pendingAnchor = new FriendTurnAttribution(null, ActionId: lastAction,
                        MembershipId: membership, AgentId: member.AgentId);
                    retainedKey = GetOrCreate(ActionKey(pendingAnchor), pendingAnchor).Key;
                }
                else if (lastAction is null)
                {
                    retainedKey = buckets.Values.Where(bucket => bucket.Snapshot is { } snapshot
                            && snapshot.Attribution.MembershipId == member.MembershipId)
                        .MaxBy(bucket => bucket.Snapshot!.FirstStartedAt ?? bucket.Snapshot.LastExecution?.StartedAt
                            ?? bucket.Snapshot.LastOutcome?.At ?? bucket.Snapshot.ObservedAt ?? DateTimeOffset.MinValue)?.Key;
                }
            }

            // E. Activity uses the current destination, each reply keeps its own.
            foreach (var bKey in bucketOrder)
            {
                var bucket = buckets[bKey];
                var attr = bucket.Attribution;
                var store = resolver as DefaultFriendTurnAnchorResolver;
                var anchor = store?.DisplayAnchor(group, attr, messageIndex) ?? attr.AnchorRootMessageId;
                foreach (var message in bucket.Messages)
                {
                    var sentAt = message.ServerCreatedAt ?? message.CreatedAt;
                    var destination = store?.DisplayAnchor(group, attr, messageIndex, sentAt)
                        ?? attr.AnchorRootMessageId ?? attr.UnloadedAnchorMessageId;
                    if (destination is not { } parent) continue;
                    messageAnchors[message] = parent;
                    // A confirmed parent on an older page is distinct from a
                    // standalone message. Keep it out of ChatItems until loaded.
                    if (parent != attr.AnchorRootMessageId && !messageIndex.ContainsKey(parent)
                        && message.MessageId is { } replyId)
                        unloadedParents[replyId] = parent;
                }

                var unloaded = attr.UnloadedAnchorMessageId;
                if (anchor is { } target && target != attr.AnchorRootMessageId && !messageIndex.ContainsKey(target))
                {
                    unloaded = target;
                    anchor = null;
                }
                if (!bucket.IsLive && (bKey != retainedKey || (anchor is null && !retainSilentRound)) && bucket.PendingCards.Count == 0
                    && !bucket.BackgroundTasks.Any(task => task.IsLiveRunning)) continue;

                var bucketPlan = bucket.IsLive && !(isActivelyWorking && rawPlan is { IsLastKnown: true }) ? rawPlan : null;
                var bucketActivityRow = bucket.IsLive ? activityRow : null;
                activeBubbleKeys.Add(bKey);
                if (!bubblesByKey.TryGetValue(bKey, out var bubble))
                {
                    bubblesByKey[bKey] = bubble = new FriendActivityBubbleViewModel(group, member, memberKey, bKey);
                    bubble.StableOrder = nextBubbleOrder++;
                }
                bubble.AnchorRootMessageId = anchor;
                bubble.TriggerMessageId = attr.SourceMessageId;
                bubble.UnloadedAnchorMessageId = anchor is null ? unloaded : null;
                bubble.ActionId = attr.ActionId;

                if (bucketPlan is not null && activeActionId is not null)
                {
                    // Explicit version attribution takes precedence over a previous bubble
                    // that already retained this Work object before the status update.
                    string? planAction = null;
                    if (bucketPlan.PlanUpdatedAt is { } version)
                    {
                        planAction = memberActivities.FirstOrDefault(pair => pair.Activity.Kind == "plan"
                            && pair.Activity.SessionKey == bucketPlan.SessionKey && pair.Activity.PlanUpdatedAt == version)
                            .Attribution?.ActionId;
                        planAction ??= memberSnapshots.FirstOrDefault(s => s.Plan?.PlanUpdatedAt == version)?.Attribution.ActionId;
                    }
                    planAction ??= bucketOrder.Where(key => key != bKey)
                        .Select(key => bubblesByKey.GetValueOrDefault(key))
                        .FirstOrDefault(other => other?.Plan == bucketPlan)?.ActionId;
                    bucketPlan = bubble.ResolveRoundPlan(bucketPlan, planAction);
                }

                // History follows the current destination independently of disclosure.
                var replies = anchor is { } rootId
                    ? bucket.Messages.Where(m => messageAnchors.GetValueOrDefault(m) == rootId).ToArray()
                    : [];
                var history = attr.ActionId is { } action ? historyByRound.GetValueOrDefault((membership, action)) : null;
                bubble.UpdateState(replies, history ?? [], bucket.PendingCards, bucketActivityRow, bucketPlan,
                    bucket.BackgroundTasks, !bucket.IsLive, messageIndex, bucket.Snapshot, bucket.TimelineActivities,
                    deferDisplayNotification: true);
                if (history is not null) hostedCards.UnionWith(history);
                foreach (var card in bucket.PendingCards) hostedCards.Add(card);
                // A later reply by a different friend must not push this activity down.
                // A steering receipt can change the destination before the first new reply.
                var lastReply = replies.LastOrDefault();
                var position = lastReply?.MessageId ?? (anchor != attr.AnchorRootMessageId ? anchor : null);
                if (position is { } id)
                {
                    if (!bubblesByReply.TryGetValue(id, out var list)) bubblesByReply[id] = list = [];
                    list.Add(bubble);
                }
                else
                {
                    // The trigger is provenance, not the position of a silent round. Keep
                    // the first observed start across attribution and completion updates.
                    if (bubble.RoundStartedAt is null)
                    {
                        var start = BucketStartedAt(member, bucket, bucketActivityRow, bucketPlan);
                        if (start != DateTimeOffset.MaxValue) bubble.RoundStartedAt = start;
                    }
                    timedBubbles.Add(bubble);
                }
            }
        }

        // Freeze an already open details view before releasing the live bubble.
        foreach (var staleKey in bubblesByKey.Keys.Where(k => !activeBubbleKeys.Contains(k)).ToArray())
        {
            bubblesByKey[staleKey].RetainAsHistorical();
            bubblesByKey[staleKey].Detach();
            bubblesByKey.Remove(staleKey);
        }

        ArrangeConversations(messageIndex, threadByReply, messageAnchors, bubblesByReply, hostedCards, timedBubbles);
    }

    private bool IsExpanded(MessageItemViewModel root) =>
        root.IsThreadExpanded || threadBarsByRoot.GetValueOrDefault(root)?.IsExpanded == true;

    private void ArrangeConversations(
        Dictionary<Guid, MessageItemViewModel> messages,
        Dictionary<MessageItemViewModel, ThreadViewModel> threads,
        Dictionary<MessageItemViewModel, Guid> anchors,
        Dictionary<Guid, List<FriendActivityBubbleViewModel>> activities,
        HashSet<InteractionCardViewModel> hostedCards,
        List<FriendActivityBubbleViewModel> timedBubbles)
    {
        // Follow confirmed trigger chains and explicit replies only. An @mention
        // by itself does not identify a user message. Never guess from chronology.
        MessageItemViewModel? UserRoot(Guid id)
        {
            for (var i = 0; i < messages.Count && messages.TryGetValue(id, out var target); i++)
            {
                if (target.IsMine) return target;
                if (anchors.TryGetValue(target, out var parent)) id = parent;
                else if (target.ReplyToMessageId is { } reply) id = reply;
                else if (target.ParentMessageId is { } root) id = root;
                else break;
            }
            return null;
        }

        var previousParents = displayParents;
        displayParents = [];
        expandedThreads.Clear();
        var children = new Dictionary<MessageItemViewModel, List<MessageItemViewModel>>();
        var moved = new Dictionary<MessageItemViewModel, int>();
        var grouped = new HashSet<ChatItemViewModel>();

        void AddMessage(MessageItemViewModel message, MessageItemViewModel? nativeRoot)
        {
            if (message.MessageId is { } messageId && unloadedParents.ContainsKey(messageId))
            {
                grouped.Add(message);
                return;
            }
            var root = anchors.TryGetValue(message, out var anchor) ? UserRoot(anchor) : null;
            // A steering message can itself be a wire reply to this friend. Keep
            // the ancestor visible instead of building a cycle in the display graph.
            for (var ancestor = root; ancestor is not null && threads.TryGetValue(ancestor, out var owner);)
            {
                if (ReferenceEquals(owner.Root, message)) { root = null; break; }
                ancestor = owner.Root.MessageId is { } idOfRoot ? DisplayParent(idOfRoot) : null;
            }
            root ??= nativeRoot;
            if (root is null || ReferenceEquals(root, message)) return;
            if (nativeRoot is not null && !ReferenceEquals(root, nativeRoot))
                moved[nativeRoot] = moved.GetValueOrDefault(nativeRoot) + 1;
            if (message.MessageId is { } id && !displayParents.TryAdd(id, root)) return;
            if (!children.TryGetValue(root, out var list)) children[root] = list = [];
            list.Add(message);
            grouped.Add(message);
        }

        foreach (var message in group.Items.OfType<MessageItemViewModel>())
            if (!message.IsReply && anchors.ContainsKey(message)) AddMessage(message, null);
        foreach (var (reply, thread) in threads)
            AddMessage(reply, thread.Root);

        // The same sender can address several friends through different turns or
        // direct reply targets in one topic. Only the indicator spans those turns.
        var recipients = group.MentionMembers.Where(member => member.AgentId.HasValue)
            .DistinctBy(member => member.AgentId).ToDictionary(member => member.AgentId!.Value);
        foreach (var bubble in bubblesByKey.Values)
        {
            var root = bubble.AnchorRootMessageId is { } anchor ? UserRoot(anchor) ?? messages.GetValueOrDefault(anchor) : null;
            var replies = root is not null ? children.GetValueOrDefault(root) : null;
            bubble.UpdateHistory(root?.MessageId, replies, messages, recipients);
        }

        var next = new List<ChatItemViewModel>();
        var usedRoots = new HashSet<MessageItemViewModel>();
        var visibleActivities = new Dictionary<Guid, List<FriendActivityBubbleViewModel>>();
        foreach (var (id, list) in activities)
        {
            var root = messages.GetValueOrDefault(id);
            // Preserve the exact reply anchor when expanded. With a folded ancestor
            // keep the activity and its pending controls at the nearest visible root.
            for (var ancestor = root; ancestor?.MessageId is { } key && displayParents.TryGetValue(key, out var parent);)
            {
                if (!IsExpanded(parent))
                    root = parent;
                ancestor = parent;
            }
            var location = root?.MessageId ?? id;
            if (!visibleActivities.TryGetValue(location, out var atRoot)) visibleActivities[location] = atRoot = [];
            atRoot.AddRange(list);
        }

        var hostedRoots = new Dictionary<FriendActivityBubbleViewModel, MessageItemViewModel>();
        void EmitActivities(Guid id)
        {
            if (!visibleActivities.Remove(id, out var list)) return;
            foreach (var bubble in list.OrderBy(b => b.StableOrder))
            {
                next.Add(bubble);
                if (hostedRoots.TryGetValue(bubble, out var root)) EmitHeader(root, next.Count - 1);
            }
        }

        // Determine visibility from the reply tree first. The tree does not dictate
        // placement: a reply to an earlier root can arrive after several later roots.
        var visible = new List<ChatItemViewModel>(group.TimelineItems.Count);
        var sideSources = group.Branches?.SideQuestions.Select(item => item.SideQuestionSourceMessageId).ToHashSet();
        void CollectThread(MessageItemViewModel root)
        {
            children.TryGetValue(root, out var replies);
            var removed = moved.GetValueOrDefault(root);
            var hasSideQuestions = sideSources?.Contains(root.MessageId) == true;
            var hasReplies = replies is not null || (root.ShowsThreadArea && !(removed > 0 && (root.ReplyCount ?? 0) <= removed && root.NewReplyCount == 0
                && root.InlineThread is { IsLoading: false, Error: null, OlderCursor: null }));
            if (!hasReplies && !hasSideQuestions) return;
            if (!usedRoots.Add(root)) return;
            var ordered = replies?.OrderBy(m => m.ChatTime).ToArray() ?? [];
            // A card already renders its own thread toggle. Only the replies need virtualized rows.
            if (root.InlineThread is { TimelineRoot: not MessageItemViewModel })
            {
                if (!root.IsThreadExpanded) return;
            }
            else
            {
                if (!threadBarsByRoot.TryGetValue(root, out var bar))
                    threadBarsByRoot[root] = bar = new FlatThreadBarViewModel(root);
                bar.Refresh(ordered, removed, hasReplies, hasSideQuestions);
                if (!bar.IsExpanded) return;
            }
            if (root.InlineThread is { } open)
                foreach (var item in open.Replies.Where(item => item.IsChatCard))
                {
                    grouped.Add(item);
                    item.IsChatChild = true;
                    visible.Add(item);
                }
            foreach (var reply in ordered)
            {
                reply.IsChatChild = true;
                reply.ChatRoot = root;
                visible.Add(reply);
                if (!reply.IsReply || children.ContainsKey(reply) || sideSources?.Contains(reply.MessageId) == true) CollectThread(reply);
            }
        }

        // Keep the original approval run intact for the trajectory and exact ID lookup.
        // Only project the remaining cards when a run spans more than one round.
        var activeRuns = new HashSet<ApprovalRunViewModel>();
        foreach (var row in group.TimelineItems)
        {
            if (row is MessageItemViewModel { IsReply: true } || row is HistoryEdgeViewModel { IsThreadEdge: true }) continue;
            if (row is InteractionCardViewModel card && hostedCards.Contains(card)) continue;
            if (row is ApprovalRunViewModel run && run.Cards.Any(hostedCards.Contains))
            {
                var remaining = run.Cards.Where(card => !hostedCards.Contains(card)).ToArray();
                if (remaining.Length < 3) visible.AddRange(remaining);
                else
                {
                    activeRuns.Add(run);
                    if (!filteredRuns.TryGetValue(run, out var filtered))
                        filteredRuns[run] = filtered = new ApprovalRunViewModel();
                    if (!filtered.Cards.SequenceEqual(remaining)) filtered.Reset(remaining);
                    visible.Add(filtered);
                }
                continue;
            }
            if (grouped.Contains(row)) continue;
            if (row is MessageItemViewModel { IsMine: false, MessageId: { } pendingId }
                && group.AwaitingMessageAttribution?.Invoke(pendingId) == true) continue;
            row.IsChatChild = false;
            visible.Add(row);
            if (row is MessageItemViewModel root)
            {
                root.ChatRoot = null;
                CollectThread(root);
            }
            if (row.CardThreadRoots is { } cardRoots)
                foreach (var cardRoot in cardRoots) CollectThread(cardRoot);
        }

        // A public message shown in a bubble can itself own a native thread.
        // When the outer topic is folded, use the existing bubble as its visible
        // root without adding another copy of the message or opening the topic.
        foreach (var bubble in bubblesByKey.Values)
        {
            var source = bubble.IsViewingLatest && bubble.IsHistoricalSnapshot ? bubble.LatestMessage : bubble.CurrentEntry?.Message;
            if (source is null || (!source.ShowsThreadArea && sideSources?.Contains(source.MessageId) != true)
                || !grouped.Contains(source)
                || usedRoots.Contains(source) || visible.Contains(source)) continue;
            CollectThread(source);
            if (usedRoots.Contains(source)) hostedRoots[bubble] = source;
        }

        foreach (var stale in filteredRuns.Keys.Where(run => !activeRuns.Contains(run)).ToArray()) filteredRuns.Remove(stale);

        static DateTimeOffset TimeOf(ChatItemViewModel row) => row switch
        {
            HistoryEdgeViewModel => DateTimeOffset.MinValue,
            DayDividerViewModel day => new DateTimeOffset(day.Date),
            SystemEventViewModel system => system.CreatedAt,
            ApprovalRunViewModel { Cards.Count: > 0 } run => run.Cards[0].CreatedAt,
            FriendActivityBubbleViewModel bubble => bubble.RoundStartedAt ?? DateTimeOffset.MaxValue,
            _ => GroupViewModel.CreatedAtOf(row) ?? DateTimeOffset.MaxValue
        };

        var spans = new Dictionary<MessageItemViewModel, (int Start, int End)>();
        void EmitHeader(MessageItemViewModel root, int index)
        {
            if (!usedRoots.Contains(root)) return;
            if (root.InlineThread is not { TimelineRoot: not MessageItemViewModel })
                next.Add(threadBarsByRoot[root]);
            if (!IsExpanded(root)) return;
            spans[root] = (index, index);
            if (root.InlineThread is { } open)
                next.AddRange(open.Replies.Where(item => item is not MessageItemViewModel && !item.IsChatCard));
        }

        visible.AddRange(timedBubbles.OrderBy(b => b.StableOrder));
        // Most refreshes already arrive in order. Only sort when a reply, a late
        // confirmation or a silent round actually crosses another row.
        IEnumerable<ChatItemViewModel> chronological = visible;
        var lastTime = DateTimeOffset.MinValue;
        foreach (var item in visible)
        {
            var time = TimeOf(item);
            if (time < lastTime)
            {
                chronological = visible.OrderBy(TimeOf);
                break;
            }
            lastTime = time;
        }
        foreach (var row in chronological)
        {
            if (row is MessageItemViewModel message)
            {
                var previous = next.LastOrDefault() as MessageItemViewModel;
                message.IsGroupStart = previous?.ChatRoot != message.ChatRoot || GroupViewModel.StartsGroup(previous, message);
            }
            next.Add(row);
            var rowIndex = next.Count - 1;
            if (row is MessageItemViewModel root) EmitHeader(root, rowIndex);
            if (row is FriendActivityBubbleViewModel timed && hostedRoots.TryGetValue(timed, out var hosted))
                EmitHeader(hosted, rowIndex);
            if (row.CardThreadRoots is { } cardRoots)
                foreach (var cardRoot in cardRoots) EmitHeader(cardRoot, rowIndex);
            if (AnchorIdOf(row) is { } id) EmitActivities(id);
            if (row is MessageItemViewModel { ChatRoot: { } parent } && spans.TryGetValue(parent, out var span))
                spans[parent] = (span.Start, next.Count - 1);
        }
        foreach (var (root, span) in spans)
            if (span.End > span.Start) expandedThreads.Add((root, span.Start, span.End));
        foreach (var remaining in visibleActivities.Keys.ToArray()) EmitActivities(remaining);
        foreach (var stale in threadBarsByRoot.Keys.Where(r => !usedRoots.Contains(r) && !children.ContainsKey(r)).ToArray())
            threadBarsByRoot.Remove(stale);
        SyncCollection(next);
        // A new mention can join an existing fold without changing any visible row.
        if (previousParents.Count != displayParents.Count
            || displayParents.Any(pair => previousParents.GetValueOrDefault(pair.Key) != pair.Value))
            DisplayParentsChanged?.Invoke();
    }

    /// <summary>
    /// Prefer execution time. A completed round can arrive with only an outcome timestamp.
    /// </summary>
    private static DateTimeOffset BucketStartedAt(MemberViewModel member, RoundBucket bucket,
        ActivityRowViewModel? row, WorkPlanViewModel? plan)
    {
        if (bucket.IsLive && member.Receiver.ActiveTurn is { } active &&
            (string.IsNullOrEmpty(bucket.Attribution.ActionId) ||
             string.Equals(active.ActionId, bucket.Attribution.ActionId, StringComparison.Ordinal))
             && active.StartedAt != default)
            return active.StartedAt;
        var start = DateTimeOffset.MaxValue;
        if (bucket.IsLive && row is not null) start = Earlier(start, row.StartedAt);
        if (bucket.Snapshot is { } snapshot)
        {
            start = Earlier(start, snapshot.FirstStartedAt);
            start = Earlier(start, snapshot.LastExecution?.StartedAt);
        }
        foreach (var activity in bucket.TimelineActivities)
            start = Earlier(start, activity.StartedAt == default ? activity.ObservedAt : activity.StartedAt);
        foreach (var message in bucket.Messages)
            start = Earlier(start, message.CreatedAt);
        if (plan is not null) start = Earlier(start, plan.UpdatedAt);
        foreach (var task in bucket.BackgroundTasks)
            start = Earlier(start, task.Row.Source.Task.StartedAt);
        foreach (var card in bucket.PendingCards)
            start = Earlier(start, card.CreatedAt);
        if (start == DateTimeOffset.MaxValue)
        {
            start = Earlier(start, bucket.Snapshot?.LastOutcome?.At ?? bucket.Snapshot?.ObservedAt);
            if (member.Receiver.LastOutcome is { } outcome && outcome.ActionId == bucket.Attribution.ActionId)
                start = Earlier(start, outcome.At);
        }
        return start;
    }

    private static DateTimeOffset Earlier(DateTimeOffset current, DateTimeOffset? candidate) =>
        candidate is { } value && value != default && value < current ? value : current;

    private static string? DetermineLiveRoundKey(
        string memberKey,
        FriendTurnAttribution liveAttribution,
        string? activeActionId,
        bool isActivelyWorking)
    {
        if (isActivelyWorking)
            return $"live:{memberKey}:{activeActionId ?? "working"}";
        if (liveAttribution.AnchorRootMessageId is { } rootId)
            return $"root:{memberKey}:{rootId:N}";
        return null;
    }

    private static Guid? AnchorIdOf(ChatItemViewModel item) => item switch
    {
        MessageItemViewModel msg => msg.MessageId,
        InteractionCardViewModel card => card.MessageId,
        DecisionCardViewModel card => card.MessageId,
        _ => null
    };

    private void SyncCollection(IReadOnlyList<ChatItemViewModel> next)
    {
        var nextSet = new HashSet<ChatItemViewModel>(next, ReferenceEqualityComparer.Instance);
        var previousSuppress = items.SuppressInsertHold;
        items.SuppressInsertHold = true;
        try
        {
            for (var i = items.Count - 1; i >= 0; i--)
            {
                if (!nextSet.Contains(items[i]))
                    items.RemoveAt(i);
            }

            for (var index = 0; index < next.Count; index++)
            {
                if (index < items.Count && ReferenceEquals(items[index], next[index])) continue;
                var existing = items.IndexOf(next[index]);
                if (existing > index)
                {
                    items.Move(existing, index);
                }
                else if (index == items.Count)
                {
                    items.SuppressInsertHold = false;
                    items.Add(next[index]);
                    items.SuppressInsertHold = true;
                }
                else
                {
                    items.Insert(index, next[index]);
                }
            }
            while (items.Count > next.Count)
                items.RemoveAt(items.Count - 1);
        }
        finally
        {
            items.SuppressInsertHold = previousSuppress;
        }

        // Relay attribution can change the display parent in this very pass. Publish
        // once the rows are final, distinguishing folded replies from unloaded ones.
        foreach (var bubble in bubblesByKey.Values)
        {
            var last = bubble.IsHistoricalSnapshot ? bubble.LatestMessage : null;
            var folded = last?.MessageId is { } id && displayParents.ContainsKey(id) && !nextSet.Contains(last);
            bubble.PublishDisplay(folded ? last : null);
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        group.TimelineItems.CollectionChanged -= OnSourceCollectionChanged;
        group.Items.CollectionChanged -= OnSourceCollectionChanged;
        group.Activity.AllRows.CollectionChanged -= OnActivityRowsChanged;
        group.Activity.PropertyChanged -= OnActivityChanged;
        group.Work.Changed -= OnWorkChanged;
        group.Background.PropertyChanged -= OnBackgroundPropertyChanged;
        group.PropertyChanged -= OnGroupPropertyChanged;
        group.ViewedBranchChanged -= OnViewedBranchChanged;
        group.WorkspaceFailuresChanged -= OnWorkspaceFailuresChanged;

        foreach (var card in observedCards) card.PropertyChanged -= OnCardPropertyChanged;
        observedCards.Clear();
        foreach (var root in observedRoots) root.PropertyChanged -= OnRootPropertyChanged;
        observedRoots.Clear();
        foreach (var thread in observedThreads)
        {
            thread.Replies.CollectionChanged -= OnThreadRepliesChanged;
            thread.PropertyChanged -= OnThreadPropertyChanged;
        }
        observedThreads.Clear();

        ResetBranchState();
        items.Clear();
    }
}
