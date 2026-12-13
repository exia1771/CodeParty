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
/// Projects a <see cref="GroupViewModel"/>'s authoritative timeline, threads, pending interactions,
/// activity rows, plans and background tasks into the Phase 1 chat presentation stream without
/// mutating <see cref="GroupViewModel.TimelineItems"/> (which remains shared with list mode).
/// <para>
/// Implements the Exia activity-snapshot baseline: every confirmed friend turn anchored to a user
/// message or reply persists as a browsable <see cref="FriendActivityBubbleViewModel"/> snapshot
/// at that boundary rather than collapsing back to plain messages when a newer round starts or the
/// friend finishes. Unrelated friends keep updating in place, old-round running background tasks
/// continue updating inside their own historical snapshot, and unattributed legacy messages stay
/// untouched at their real chronological positions.
/// </para>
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
        public List<InteractionCardViewModel> HistoryCards { get; } = [];
        public List<InteractionCardViewModel> PendingCards { get; } = [];
        public List<BackgroundTaskItemViewModel> BackgroundTasks { get; } = [];
        public List<TimelineActivityView> TimelineActivities { get; } = [];
    }

    private readonly GroupViewModel group;
    private readonly ChatItemCollection items = [];
    private readonly Dictionary<string, FriendActivityBubbleViewModel> bubblesByKey = new(StringComparer.Ordinal);
    private readonly HashSet<string> retainedPendingSnapshot = new(StringComparer.Ordinal);
    private long nextBubbleOrder;
    private readonly Dictionary<MessageItemViewModel, FlatThreadBarViewModel> threadBarsByRoot = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<InteractionCardViewModel> observedCards = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<MessageItemViewModel> observedRoots = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<ThreadViewModel> observedThreads = new(ReferenceEqualityComparer.Instance);

    private Guid? trackedBranchId;
    private bool rebuilding;
    private bool pendingRebuild;
    private bool disposed;

    public ChatStreamProjection(GroupViewModel group)
    {
        this.group = group;
        trackedBranchId = CurrentBranchId();

        group.TimelineItems.CollectionChanged += OnSourceCollectionChanged;
        group.Items.CollectionChanged += OnSourceCollectionChanged;
        group.Activity.AllRows.CollectionChanged += OnActivityRowsChanged;
        group.Work.Changed += OnWorkChanged;
        group.Background.Visible.CollectionChanged += OnBackgroundChanged;
        group.Background.PropertyChanged += OnBackgroundPropertyChanged;
        group.PropertyChanged += OnGroupPropertyChanged;
        group.ViewedBranchChanged += OnViewedBranchChanged;
        group.WorkspaceFailuresChanged += OnWorkspaceFailuresChanged;

        Rebuild();
    }

    public ObservableCollection<ChatItemViewModel> Items => items;

    public IReadOnlyCollection<FriendActivityBubbleViewModel> ActiveBubbles => bubblesByKey.Values;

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

    private void OnSourceCollectionChanged(object? sender, NotifyCollectionChangedEventArgs args) => Rebuild();
    private void OnActivityRowsChanged(object? sender, NotifyCollectionChangedEventArgs args) => Rebuild();
    private void OnWorkChanged(WorkChange change) => Rebuild();
    private void OnBackgroundChanged(object? sender, NotifyCollectionChangedEventArgs args) => Rebuild();
    private void OnBackgroundPropertyChanged(object? sender, PropertyChangedEventArgs args) => Rebuild();
    private void OnWorkspaceFailuresChanged() => Rebuild();

    private void OnGroupPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(GroupViewModel.Members) or nameof(GroupViewModel.DirectFriend)
            or nameof(GroupViewModel.Thread) or nameof(GroupViewModel.TurnAnchorResolver)
            or nameof(GroupViewModel.UserCallName) or null or "")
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
        retainedPendingSnapshot.Clear();
        nextBubbleOrder = 0;
        threadBarsByRoot.Clear();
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

        var currentRoots = new HashSet<MessageItemViewModel>(group.Items.OfType<MessageItemViewModel>(), ReferenceEqualityComparer.Instance);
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

        var currentThreads = new HashSet<ThreadViewModel>(DefaultFriendTurnAnchorResolver.EnumerateThreads(group), ReferenceEqualityComparer.Instance);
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
        if (args.PropertyName is nameof(MessageItemViewModel.ShowsThreadArea)
            or nameof(MessageItemViewModel.IsThreadExpanded)
            or nameof(MessageItemViewModel.IsThreadFolded)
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
        if (args.PropertyName is nameof(ThreadViewModel.IsLoading) or nameof(ThreadViewModel.Error) or null or "")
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
        var threadsByRootId = new Dictionary<Guid, ThreadViewModel>();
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
                threadsByRootId.TryAdd(rootId, thread);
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
            list.Sort((a, b) => a.CreatedAt.CompareTo(b.CreatedAt));

        // 4. Collect all interaction cards per requester (both pending and settled).
        var allCardsByKey = new Dictionary<string, List<InteractionCardViewModel>>(StringComparer.Ordinal);
        var pendingByKey = new Dictionary<string, List<InteractionCardViewModel>>(StringComparer.Ordinal);
        foreach (var card in group.Items.OfType<InteractionCardViewModel>())
        {
            if (card.Requester is null) continue;
            RegisterMember(card.Requester);
            var key = ActivityBarViewModel.MemberKey(card.Requester);
            if (!allCardsByKey.TryGetValue(key, out var allList))
                allCardsByKey[key] = allList = [];
            allList.Add(card);

            if (card.IsPending)
            {
                if (!pendingByKey.TryGetValue(key, out var pendingList))
                    pendingByKey[key] = pendingList = [];
                pendingList.Add(card);
            }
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
        var resolver = group.TurnAnchorResolver;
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

        // 6. Partition each active friend's evidence into persistent per-round snapshot buckets.
        var activeBubbleKeys = new HashSet<string>(StringComparer.Ordinal);
        var bubblesByAnchorId = new Dictionary<Guid, List<FriendActivityBubbleViewModel>>();
        var replacedStandalone = new Dictionary<MessageItemViewModel, FriendActivityBubbleViewModel>(ReferenceEqualityComparer.Instance);
        var replacedReplies = new Dictionary<MessageItemViewModel, FriendActivityBubbleViewModel>(ReferenceEqualityComparer.Instance);
        var collapsedThreadActiveBubbles = new Dictionary<MessageItemViewModel, List<FriendActivityBubbleViewModel>>(ReferenceEqualityComparer.Instance);
        var bubbleThreadRoot = new Dictionary<FriendActivityBubbleViewModel, MessageItemViewModel>(ReferenceEqualityComparer.Instance);
        var suppressedTopLevel = new HashSet<MessageItemViewModel>(ReferenceEqualityComparer.Instance);
        var hostedCards = new HashSet<InteractionCardViewModel>(ReferenceEqualityComparer.Instance);
        var tailBubbles = new List<(FriendActivityBubbleViewModel Bubble, DateTimeOffset StartedAt)>();
        // A confirmed round that was live and has no durable snapshot yet must not vanish when the
        // next round starts. Keep its last visible state at the confirmed anchor until evidence arrives.
        var retainedLiveBubbles = bubblesByKey
            .Where(entry => entry.Value.AnchorRootMessageId is not null
                && (!entry.Value.IsHistoricalSnapshot || retainedPendingSnapshot.Contains(entry.Key)))
            .ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal);

        foreach (var memberKey in memberOrder)
        {
            var member = membersByKey[memberKey];
            friendMessagesByKey.TryGetValue(memberKey, out var msgs);
            msgs ??= [];
            allCardsByKey.TryGetValue(memberKey, out var memberCards);
            memberCards ??= [];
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

            var activeActionId = DefaultFriendTurnAnchorResolver.ActiveActionOf(group, member);
            var isActivelyWorking = activeActionId is not null
                || member.Receiver.IsResponding
                || activityRow?.IsWorking == true;

            var isActiveInBranch = msgs.Count > 0
                || pending.Count > 0
                || isActivelyWorking
                || activityRow is { HasTurn: true } or { HasWorkspaceWarning: true } or { IsStopped: true } or { IsRecord: true }
                || rawPlan is not null
                || allBgForMember.Count > 0
                || memberSnapshots.Count > 0
                || memberActivities.Count > 0;

            if (!isActiveInBranch) continue;

            var liveAttribution = resolver.ResolveAnchor(group, member, msgs, pending, activityRow, messageIndex);
            var liveRoundKey = DetermineLiveRoundKey(memberKey, liveAttribution, activeActionId, isActivelyWorking);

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
            var unattributedMsgs = new List<MessageItemViewModel>();
            foreach (var msg in msgs)
            {
                var ma = resolver.ResolveMessageAttribution(group, msg, messageIndex);
                if (ma is { AnchorRootMessageId: { } rootId })
                {
                    var key = !string.IsNullOrEmpty(ma.ActionId)
                        ? $"act:{memberKey}:{ma.ActionId}"
                        : $"root:{memberKey}:{rootId:N}";
                    GetOrCreate(key, ma).Messages.Add(msg);
                }
                else if (ma is { ActionId: { Length: > 0 } msgAction })
                {
                    var key = $"act:{memberKey}:{msgAction}";
                    GetOrCreate(key, ma).Messages.Add(msg);
                }
                else
                {
                    unattributedMsgs.Add(msg);
                }
            }

            // B. Group attributed cards (pending cards -> priority bar; settled attributed cards -> browsable history entries).
            var unattributedPending = new List<InteractionCardViewModel>();
            foreach (var card in memberCards)
            {
                var ca = resolver.ResolveMessageAttribution(group, card.MessageId, messageIndex);
                if (ca is { AnchorRootMessageId: { } cardRoot })
                {
                    var key = !string.IsNullOrEmpty(ca.ActionId)
                        ? $"act:{memberKey}:{ca.ActionId}"
                        : $"root:{memberKey}:{cardRoot:N}";
                    var bucket = GetOrCreate(key, ca);
                    if (card.IsPending) bucket.PendingCards.Add(card);
                    else bucket.HistoryCards.Add(card);
                }
                else if (ca is { ActionId: { Length: > 0 } cardAction })
                {
                    var key = $"act:{memberKey}:{cardAction}";
                    var bucket = GetOrCreate(key, ca);
                    if (card.IsPending) bucket.PendingCards.Add(card);
                    else bucket.HistoryCards.Add(card);
                }
                else if (card.IsPending)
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
                        ? $"act:{memberKey}:{ta.ActionId}"
                        : $"root:{memberKey}:{bgRoot:N}";
                    GetOrCreate(key, ta).BackgroundTasks.Add(task);
                }
                else if (ta is { ActionId: { Length: > 0 } bgAction })
                {
                    var key = $"act:{memberKey}:{bgAction}";
                    GetOrCreate(key, ta).BackgroundTasks.Add(task);
                }
                else
                {
                    unattributedBg.Add(task);
                }
            }

            // C2. Attach official durable snapshots (deduplicated by exact branch+membership+action key;
            //     also materializes silent rounds that produced no public message but have observed execution/outcome/plan/usage).
            foreach (var snapshot in memberSnapshots)
            {
                var sa = resolver.ProjectAttribution(group, snapshot.Attribution, messageIndex);
                if (string.IsNullOrEmpty(sa.ActionId)) continue;
                var key = $"act:{memberKey}:{sa.ActionId}";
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
                var key = $"act:{memberKey}:{aa.ActionId}";
                var bucket = GetOrCreate(key, aa);
                bucket.TimelineActivities.Add(activity);
            }

            // D. Ensure the friend's current live round bucket exists ONLY when genuinely live/waiting/recoverable.
            //    When a friend finishes cleanly (idle, no pending cards, no stop/resume/warning), their confirmed
            //    round bucket stays as a browsable historical snapshot (IsHistoricalSnapshot = true) in place.
            var hasLiveState = isActivelyWorking
                || unattributedPending.Count > 0
                || activityRow is { HasTurn: true } or { HasWorkspaceWarning: true } or { IsStopped: true }
                || (rawPlan is { IsLastKnown: false } && member.Presence is Presence.Working or Presence.Waiting)
                || unattributedBg.Count > 0;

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

            // E. Materialize every confirmed/live bucket into its own persistent FriendActivityBubbleViewModel.
            foreach (var bKey in bucketOrder)
            {
                var bucket = buckets[bKey];
                var isHistorical = !bucket.IsLive;
                var bucketPlan = bucket.IsLive
                    ? (isActivelyWorking && rawPlan is { IsLastKnown: true } ? null : rawPlan)
                    : null;
                var bucketActivityRow = bucket.IsLive ? activityRow : null;

                var topLevelMessages = bucket.Messages.Where(m => !m.IsReply).ToList();
                var replyMessages = bucket.Messages.Where(m => m.IsReply).ToList();
                var isMixedTopAndReply = topLevelMessages.Count > 0 && replyMessages.Count > 0;
                var isPureReplyBucket = topLevelMessages.Count == 0 && replyMessages.Count > 0;

                MessageItemViewModel? expandedAnchorReply = null;
                MessageItemViewModel? collapsedReplyRoot = null;
                if (isPureReplyBucket)
                {
                    for (var i = replyMessages.Count - 1; i >= 0; i--)
                    {
                        var candidate = replyMessages[i];
                        if (threadByReply.TryGetValue(candidate, out var t))
                        {
                            if (t.Root.IsThreadExpanded)
                            {
                                expandedAnchorReply = candidate;
                                break;
                            }
                            collapsedReplyRoot ??= t.Root;
                        }
                        else if (candidate.ParentMessageId is { } parentId)
                        {
                            if (threadsByRootId.TryGetValue(parentId, out var tById))
                                collapsedReplyRoot ??= tById.Root;
                            else if (messageIndex.TryGetValue(parentId, out var parentMsg) && !parentMsg.IsReply)
                                collapsedReplyRoot ??= parentMsg;
                        }
                    }
                }

                var bucketHasLiveVisuals = bucket.PendingCards.Count > 0
                    || (bucket.IsLive && (isActivelyWorking
                        || activityRow is { HasTurn: true } or { HasWorkspaceWarning: true } or { IsStopped: true } or { IsRecord: true }
                        || bucketPlan is not null))
                    || bucket.BackgroundTasks.Count > 0
                    || bucket.HistoryCards.Count > 0
                    || !string.IsNullOrEmpty(bucket.Attribution.ActionId)
                    || bucket.Snapshot is not null
                    || bucket.TimelineActivities.Count > 0;

                var bucketHasActiveOrPending = bucket.PendingCards.Count > 0 || (bucket.IsLive && isActivelyWorking);

                // Thread-reply-only turns belong strictly to their thread:
                // - Collapsed thread: hide ALL reply message bodies (including active turns); only retain a status/pending
                //   bubble below the thread bar when actively working or awaiting user confirmation.
                // - Expanded thread: keep every reply in the round readable in chronological order (no in-bubble paging
                //   hiding earlier consecutive replies); host only the latest loaded reply on the activity bubble.
                if (isPureReplyBucket)
                {
                    if (expandedAnchorReply is not null)
                    {
                        if (!bucketHasLiveVisuals) continue;
                    }
                    else
                    {
                        if (!bucketHasActiveOrPending)
                        {
                            // The folded thread owns this hidden reply. Retention must not emit it
                            // again as a standalone bubble under its activity anchor.
                            retainedLiveBubbles.Remove(bKey);
                            foreach (var card in bucket.HistoryCards) hostedCards.Add(card);
                            continue;
                        }
                    }
                }

                List<MessageItemViewModel> hostedMessages;
                IReadOnlyList<InteractionCardViewModel> hostedHistoryCards;
                if (isMixedTopAndReply)
                {
                    // Keep thread replies inside their thread so they are neither leaked when collapsed nor duplicated when expanded.
                    hostedMessages = topLevelMessages;
                    hostedHistoryCards = bucket.HistoryCards;
                }
                else if (isPureReplyBucket)
                {
                    if (expandedAnchorReply is not null)
                    {
                        hostedMessages = [expandedAnchorReply];
                        hostedHistoryCards = bucket.HistoryCards
                            .Where(c => c.CreatedAt <= expandedAnchorReply.CreatedAt)
                            .ToList();
                    }
                    else
                    {
                        // Collapsed thread: suppress all reply message bodies and settled cards; keep only live status & pending cards.
                        hostedMessages = [];
                        hostedHistoryCards = [];
                    }
                }
                else
                {
                    hostedMessages = bucket.Messages;
                    hostedHistoryCards = bucket.HistoryCards;
                }

                activeBubbleKeys.Add(bKey);
                if (!bubblesByKey.TryGetValue(bKey, out var bubble))
                {
                    bubblesByKey[bKey] = bubble = new FriendActivityBubbleViewModel(group, member, memberKey, bKey);
                    bubble.StableOrder = nextBubbleOrder++;
                }

                bubble.AnchorRootMessageId = bucket.Attribution.AnchorRootMessageId;
                bubble.TriggerMessageId = bucket.Attribution.SourceMessageId;
                bubble.UnloadedAnchorMessageId = bucket.Attribution.UnloadedAnchorMessageId;
                bubble.ActionId = bucket.Attribution.ActionId;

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

                bubble.UpdateState(
                    hostedMessages,
                    hostedHistoryCards,
                    bucket.PendingCards,
                    bucketActivityRow,
                    bucketPlan,
                    bucket.BackgroundTasks,
                    historical: isHistorical,
                    messageIndex,
                    bucket.Snapshot,
                    bucket.TimelineActivities);

                foreach (var card in bucket.PendingCards) hostedCards.Add(card);
                foreach (var card in hostedHistoryCards) hostedCards.Add(card);
                if (isPureReplyBucket && expandedAnchorReply is null)
                {
                    foreach (var card in bucket.HistoryCards) hostedCards.Add(card);
                }

                if (isPureReplyBucket)
                {
                    bubble.ReplacedStandaloneMessage = null;
                    if (expandedAnchorReply is not null)
                    {
                        replacedReplies[expandedAnchorReply] = bubble;
                        continue;
                    }
                    if (collapsedReplyRoot is not null)
                    {
                        if (!collapsedThreadActiveBubbles.TryGetValue(collapsedReplyRoot, out var activeList))
                            collapsedThreadActiveBubbles[collapsedReplyRoot] = activeList = [];
                        activeList.Add(bubble);
                        continue;
                    }
                }

                if (bucket.Attribution.AnchorRootMessageId is { } anchorId)
                {
                    bubble.ReplacedStandaloneMessage = null;
                    if (!bubblesByAnchorId.TryGetValue(anchorId, out var anchoredList))
                        bubblesByAnchorId[anchorId] = anchoredList = [];
                    anchoredList.Add(bubble);

                    var primaryTop = hostedMessages.Count > 0 ? hostedMessages[^1] : null;
                    if (primaryTop is { IsReply: false, ShowsThreadArea: true })
                    {
                        bubbleThreadRoot[bubble] = primaryTop;
                        suppressedTopLevel.Add(primaryTop);
                    }

                    foreach (var m in hostedMessages)
                    {
                        if (m.IsReply || ReferenceEquals(m, primaryTop)) continue;
                        if (!m.ShowsThreadArea) suppressedTopLevel.Add(m);
                    }
                    if (primaryTop is { IsReply: false, ShowsThreadArea: false })
                        suppressedTopLevel.Add(primaryTop);
                }
                else if (bucket.IsLive && isActivelyWorking)
                {
                    // Unattributed or unloaded-anchor live turn: never steal prior standalone messages!
                    bubble.ReplacedStandaloneMessage = null;
                    tailBubbles.Add((bubble, BucketStartedAt(member, bucket, bucketActivityRow, bucketPlan)));
                }
                else
                {
                    // Confirmed action whose anchor is unloaded: place at the latest standalone message of THIS bucket.
                    var anchorMsg = hostedMessages.LastOrDefault(m => !m.IsReply);
                    if (anchorMsg is not null)
                    {
                        bubble.ReplacedStandaloneMessage = anchorMsg;
                        replacedStandalone[anchorMsg] = bubble;
                        foreach (var m in hostedMessages)
                        {
                            if (!ReferenceEquals(m, anchorMsg) && !m.IsReply && !m.ShowsThreadArea)
                                suppressedTopLevel.Add(m);
                        }
                    }
                    else
                    {
                        bubble.ReplacedStandaloneMessage = null;
                        tailBubbles.Add((bubble, BucketStartedAt(member, bucket, bucketActivityRow, bucketPlan)));
                    }
                }
            }

            // F. Unattributed legacy standalone messages (never guessed onto a user root, never suppressed!).
            //    When this friend already has attributed/live round buckets and no unattributed pending/background work,
            //    leave extra unattributed legacy messages as plain chronological MessageItemViewModels at their real time.
            var needsUnattributedBubble = unattributedPending.Count > 0
                || unattributedBg.Count > 0
                || (liveRoundKey is null && buckets.Count == 0 && (unattributedMsgs.Count > 0 || hasLiveState));
            if (needsUnattributedBubble)
            {
                var latestStandalone = unattributedMsgs.LastOrDefault(m => !m.IsReply);
                var unattrKey = $"unattr:{memberKey}";
                var attachLiveToUnattr = liveRoundKey is null;

                if (latestStandalone is not null)
                {
                    activeBubbleKeys.Add(unattrKey);
                    if (!bubblesByKey.TryGetValue(unattrKey, out var bubble))
                    {
                        bubblesByKey[unattrKey] = bubble = new FriendActivityBubbleViewModel(group, member, memberKey, unattrKey);
                        bubble.StableOrder = nextBubbleOrder++;
                    }

                    bubble.AnchorRootMessageId = null;
                    bubble.TriggerMessageId = null;
                    bubble.UnloadedAnchorMessageId = null;
                    bubble.ActionId = null;
                    bubble.ReplacedStandaloneMessage = latestStandalone;

                    // Host ONLY latestStandalone inside this unattributed bubble so earlier unattributed
                    // standalone messages stay rendered cleanly above without being duplicated in its history.
                    bubble.UpdateState(
                        [latestStandalone],
                        [],
                        unattributedPending,
                        attachLiveToUnattr ? activityRow : null,
                        attachLiveToUnattr ? rawPlan : null,
                        unattributedBg,
                        historical: !attachLiveToUnattr,
                        messageIndex);

                    foreach (var card in unattributedPending) hostedCards.Add(card);
                    replacedStandalone[latestStandalone] = bubble;
                }
                else if (unattributedPending.Count > 0 || unattributedBg.Count > 0 || (attachLiveToUnattr && hasLiveState))
                {
                    activeBubbleKeys.Add(unattrKey);
                    if (!bubblesByKey.TryGetValue(unattrKey, out var bubble))
                    {
                        bubblesByKey[unattrKey] = bubble = new FriendActivityBubbleViewModel(group, member, memberKey, unattrKey);
                        bubble.StableOrder = nextBubbleOrder++;
                    }

                    bubble.AnchorRootMessageId = null;
                    bubble.TriggerMessageId = null;
                    bubble.UnloadedAnchorMessageId = null;
                    bubble.ActionId = null;
                    bubble.ReplacedStandaloneMessage = null;

                    bubble.UpdateState(
                        [],
                        [],
                        unattributedPending,
                        attachLiveToUnattr ? activityRow : null,
                        attachLiveToUnattr ? rawPlan : null,
                        unattributedBg,
                        historical: !attachLiveToUnattr,
                        messageIndex);

                    foreach (var card in unattributedPending) hostedCards.Add(card);
                    tailBubbles.Add((bubble, UnattributedStartedAt(activityRow, rawPlan, unattributedBg)));
                }
            }
        }

        // Keep a previously confirmed live round at its anchor until its snapshot (or another
        // durable observation) arrives. A newly attributed round with the same logical key is
        // authoritative and takes over immediately, so this never keeps a superseded duplicate.
        // Scope both sets by member. A broadcast can give A and B the same action and anchor;
        // B staying on the old round must not hide A's retained old bubble (and vice versa).
        var activeActions = new HashSet<(string MemberKey, string Action)>();
        var activeAnchors = new HashSet<(string MemberKey, Guid Anchor)>();
        foreach (var key in activeBubbleKeys)
        {
            if (!bubblesByKey.TryGetValue(key, out var activeBubble)) continue;
            if (!string.IsNullOrEmpty(activeBubble.ActionId))
                activeActions.Add((activeBubble.MemberKey, activeBubble.ActionId));
            if (activeBubble.AnchorRootMessageId is { } activeAnchor)
                activeAnchors.Add((activeBubble.MemberKey, activeAnchor));
        }

        foreach (var (key, bubble) in retainedLiveBubbles)
        {
            if (activeBubbleKeys.Contains(key))
            {
                retainedPendingSnapshot.Remove(key);
                continue;
            }
            if (bubble.AnchorRootMessageId is not { } anchorId) continue;
            if (messageIndex.TryGetValue(anchorId, out var anchorMessage)
                && threadByReply.TryGetValue(anchorMessage, out var anchorThread)
                && !anchorThread.Root.IsThreadExpanded)
                continue;
            if (!string.IsNullOrEmpty(bubble.ActionId)
                    ? activeActions.Contains((bubble.MemberKey, bubble.ActionId))
                    : activeAnchors.Contains((bubble.MemberKey, anchorId)))
                continue;

            bubble.RetainAsHistorical();
            retainedPendingSnapshot.Add(key);
            activeBubbleKeys.Add(key);
            if (!bubblesByAnchorId.TryGetValue(anchorId, out var retainedAtAnchor))
                bubblesByAnchorId[anchorId] = retainedAtAnchor = [];
            retainedAtAnchor.Add(bubble);
        }

        // Retention appends a frozen bubble after the active list. Restore the stable creation
        // order so multiple bubbles under one root never swap between rebuilds.
        foreach (var anchored in bubblesByAnchorId.Values)
        {
            if (anchored.Count > 1)
                anchored.Sort((left, right) => left.StableOrder.CompareTo(right.StableOrder));
        }

        // Remove bubbles for snapshots no longer present in this branch.
        foreach (var staleKey in bubblesByKey.Keys.Where(k => !activeBubbleKeys.Contains(k)).ToArray())
        {
            bubblesByKey[staleKey].Detach();
            bubblesByKey.Remove(staleKey);
            retainedPendingSnapshot.Remove(staleKey);
        }

        // 7. Build ordered ChatItems projection from GroupViewModel.TimelineItems + anchored snapshots.
        var next = new List<ChatItemViewModel>(group.TimelineItems.Count + bubblesByKey.Count + 8);
        var usedRoots = new HashSet<MessageItemViewModel>(ReferenceEqualityComparer.Instance);
        var emittedAnchorIds = new HashSet<Guid>();
        var threadReplyRefs = new HashSet<ChatItemViewModel>(
            DefaultFriendTurnAnchorResolver.EnumerateThreads(group).SelectMany(t => t.Replies),
            ReferenceEqualityComparer.Instance);

        void EmitBubble(FriendActivityBubbleViewModel bubble)
        {
            next.Add(bubble);
            foreach (var hosted in bubble.CurrentRoundMessages)
            {
                if (!hosted.IsReply && hosted.MessageId is { } hostedId && suppressedTopLevel.Contains(hosted))
                    EmitAnchoredBubbles(hostedId);
            }
            if (bubbleThreadRoot.TryGetValue(bubble, out var bubbleRoot) && bubbleRoot.ShowsThreadArea)
                EmitThreadArea(bubbleRoot);
        }

        void EmitAnchoredBubbles(Guid anchorId)
        {
            if (bubblesByAnchorId.TryGetValue(anchorId, out var anchoredBubbles) && emittedAnchorIds.Add(anchorId))
            {
                foreach (var bubble in anchoredBubbles)
                    EmitBubble(bubble);
            }
        }

        void EmitThreadArea(MessageItemViewModel rootMsg)
        {
            if (!usedRoots.Add(rootMsg)) return;
            if (!threadBarsByRoot.TryGetValue(rootMsg, out var bar))
                threadBarsByRoot[rootMsg] = bar = new FlatThreadBarViewModel(rootMsg);

            bar.Refresh(0);
            next.Add(bar);

            if (rootMsg.IsThreadExpanded && rootMsg.InlineThread is { } openThread)
            {
                foreach (var replyItem in openThread.Replies)
                {
                    if (replyItem is MessageItemViewModel replyMsg)
                    {
                        if (replacedReplies.TryGetValue(replyMsg, out var replyBubble))
                            next.Add(replyBubble);
                        else
                            next.Add(replyMsg);
                        if (replyMsg.MessageId is { } replyId)
                            EmitAnchoredBubbles(replyId);
                    }
                    else
                    {
                        next.Add(replyItem);
                    }
                }
            }
            else
            {
                if (rootMsg.InlineThread is { } collapsedThread)
                {
                    // Keep collapsed thread replies hidden, while preserving any top-level/silent/live bubbles
                    // anchored to a folded reply directly below the bar (never dropped or pushed to tail).
                    foreach (var reply in collapsedThread.Replies.OfType<MessageItemViewModel>())
                    {
                        if (reply.MessageId is { } replyId)
                            EmitAnchoredBubbles(replyId);
                    }
                }
                if (collapsedThreadActiveBubbles.TryGetValue(rootMsg, out var activeReplyBubbles))
                {
                    foreach (var activeBubble in activeReplyBubbles)
                        next.Add(activeBubble);
                }
            }
        }

        foreach (var row in group.TimelineItems)
        {
            if (row is MessageItemViewModel { IsReply: true } || threadReplyRefs.Contains(row)) continue;
            if (row is HistoryEdgeViewModel { IsThreadEdge: true }) continue;

            if (row is InteractionCardViewModel card && hostedCards.Contains(card))
                continue;

            if (row is MessageItemViewModel suppressedMsg && suppressedTopLevel.Contains(suppressedMsg))
                continue;

            var anchorId = AnchorIdOf(row);

            if (row is MessageItemViewModel msg && replacedStandalone.TryGetValue(msg, out var standaloneBubble))
                next.Add(standaloneBubble);
            else
                next.Add(row);

            // Emit bubbles anchored directly to this root BEFORE later thread replies so that a user reply
            // inside the thread forms a clean chronological boundary (Round 1 snapshot above -> user reply -> Round 2 below).
            if (anchorId is { } rootKey)
                EmitAnchoredBubbles(rootKey);

            // Emit flat thread summary bar + replies (collapsed hides all replies; expanded shows all replies in order once).
            if (row is MessageItemViewModel rootMsg && rootMsg.ShowsThreadArea)
                EmitThreadArea(rootMsg);
        }

        // Emit any anchored bubbles whose anchor wasn't visited (safety net) + unattributed live tail bubbles.
        foreach (var (anchorId, list) in bubblesByAnchorId)
        {
            if (emittedAnchorIds.Add(anchorId))
            {
                foreach (var bubble in list) EmitBubble(bubble);
            }
        }
        // Unanchored live bubbles keep their chronological start order, independent of roster order.
        // Anchored bubbles stay at their confirmed anchor; only the tail is ordered here.
        foreach (var tail in tailBubbles
                     .Select((entry, order) => (entry, order))
                     .OrderBy(item => item.entry.StartedAt)
                     .ThenBy(item => item.order))
            next.Add(tail.entry.Bubble);

        foreach (var staleRoot in threadBarsByRoot.Keys.Where(r => !usedRoots.Contains(r)).ToArray())
            threadBarsByRoot.Remove(staleRoot);

        SyncCollection(next);
    }

    /// <summary>
    /// Start time used only to order unanchored live activity bubbles at the tail. The newest
    /// evidence wins only when it is earlier than what is already known, so a late detail update
    /// cannot move an older live round below a newer one. <see cref="DateTimeOffset.MaxValue"/>
    /// means no time evidence: callers retain their existing roster order for that tie.
    /// </summary>
    private static DateTimeOffset BucketStartedAt(MemberViewModel member, RoundBucket bucket,
        ActivityRowViewModel? row, WorkPlanViewModel? plan)
    {
        var start = DateTimeOffset.MaxValue;
        if (bucket.IsLive && row is not null) start = Earlier(start, row.StartedAt);
        if (bucket.IsLive && member.Receiver.ActiveTurn is { } active &&
            (string.IsNullOrEmpty(bucket.Attribution.ActionId) ||
             string.Equals(active.ActionId, bucket.Attribution.ActionId, StringComparison.Ordinal)))
            start = Earlier(start, active.StartedAt);
        if (bucket.Snapshot is { } snapshot)
        {
            start = Earlier(start, snapshot.FirstStartedAt);
            start = Earlier(start, snapshot.LastExecution?.StartedAt);
            start = Earlier(start, snapshot.ObservedAt);
        }
        foreach (var activity in bucket.TimelineActivities)
            start = Earlier(start, activity.StartedAt == default ? activity.ObservedAt : activity.StartedAt);
        foreach (var message in bucket.Messages)
            start = Earlier(start, message.CreatedAt);
        if (plan is not null) start = Earlier(start, plan.UpdatedAt);
        foreach (var task in bucket.BackgroundTasks)
            start = Earlier(start, task.Row.Source.Task.StartedAt);
        return start;
    }

    private static DateTimeOffset UnattributedStartedAt(ActivityRowViewModel? row, WorkPlanViewModel? plan,
        IReadOnlyList<BackgroundTaskItemViewModel> tasks)
    {
        var start = DateTimeOffset.MaxValue;
        if (row is not null) start = Earlier(start, row.StartedAt);
        if (plan is not null) start = Earlier(start, plan.UpdatedAt);
        foreach (var task in tasks) start = Earlier(start, task.Row.Source.Task.StartedAt);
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
        if (!string.IsNullOrEmpty(liveAttribution.ActionId))
            return $"act:{memberKey}:{liveAttribution.ActionId}";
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
        var previousSuppress = items.SuppressInsertHold;
        items.SuppressInsertHold = true;
        try
        {
            var nextSet = new HashSet<ChatItemViewModel>(next, ReferenceEqualityComparer.Instance);
            for (var i = items.Count - 1; i >= 0; i--)
            {
                if (!nextSet.Contains(items[i]))
                    items.RemoveAt(i);
            }

            if (next.Count > 0 && (items.Count == 0 || !ReferenceEquals(items[^1], next[^1])))
            {
                var existingTail = items.IndexOf(next[^1]);
                if (existingTail >= 0)
                    items.RemoveAt(existingTail);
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
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        group.TimelineItems.CollectionChanged -= OnSourceCollectionChanged;
        group.Items.CollectionChanged -= OnSourceCollectionChanged;
        group.Activity.AllRows.CollectionChanged -= OnActivityRowsChanged;
        group.Work.Changed -= OnWorkChanged;
        group.Background.Visible.CollectionChanged -= OnBackgroundChanged;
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
