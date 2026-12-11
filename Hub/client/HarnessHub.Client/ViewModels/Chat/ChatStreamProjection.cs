using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.ViewModels.Background;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.ViewModels.Overview.Work;

namespace HarnessHub.Client.ViewModels.Chat;

/// <summary>
/// Projects a <see cref="GroupViewModel"/>'s authoritative timeline, threads, pending interactions,
/// activity rows, plans and background tasks into the Phase 1 chat presentation stream without
/// mutating <see cref="GroupViewModel.TimelineItems"/> (which remains shared with list mode).
/// </summary>
public sealed class ChatStreamProjection : IDisposable
{
    public const int DefaultCollapsedPreviewCount = 3;

    private sealed class ChatItemCollection : ObservableCollection<ChatItemViewModel>, ChatScroll.IScrollAnchorPolicy
    {
        public bool SuppressInsertHold { get; set; }
    }

    private readonly GroupViewModel group;
    private readonly ChatItemCollection items = [];
    private readonly Dictionary<string, FriendActivityBubbleViewModel> bubblesByKey = new(StringComparer.Ordinal);
    private readonly Dictionary<MessageItemViewModel, FlatThreadBarViewModel> threadBarsByRoot = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<Guid, OldRoundActivityViewModel> oldRoundByRoot = [];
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

    /// <summary>
    /// Resolves a message ID to the visible chat-stream item (either directly in the stream or hosted
    /// inside an anchored friend activity bubble, selecting that message if needed).
    /// </summary>
    public ChatItemViewModel? ResolveDisplayItem(Guid messageId)
    {
        if (messageId == Guid.Empty) return null;

        // Prefer a direct item already rendered in the chat stream (e.g., expanded reply or root).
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
                    || bubble.PendingInteractions.Any(card => card.MessageId == messageId):
                    return bubble;
            }
        }

        // Fall back to a message inside a friend's activity bubble history.
        foreach (var bubble in bubblesByKey.Values)
        {
            if (bubble.SelectMessageById(messageId) && items.Contains(bubble))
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
            or nameof(GroupViewModel.Thread) or nameof(GroupViewModel.TurnAnchorResolver) or null or "")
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
        threadBarsByRoot.Clear();
        oldRoundByRoot.Clear();
    }

    private void SyncObservations()
    {
        // Watch interaction cards so IsPending transitions immediately move cards out of bubbles into history.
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

        // Watch root messages for thread fold/count/inlineThread transitions.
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

        // Watch inline threads so replies and loading state update previews & friend histories.
        var currentThreads = new HashSet<ThreadViewModel>(group.InlineThreads, ReferenceEqualityComparer.Instance);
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

        // 1. Gather all conversation members + any authors present in messages/cards.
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

        // 2. Collect all friend messages in this branch (top-level + loaded thread replies), deduplicated & chronological.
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
        foreach (var thread in group.InlineThreads)
        {
            foreach (var reply in thread.Replies.OfType<MessageItemViewModel>())
                AddFriendMessage(reply);
        }
        foreach (var list in friendMessagesByKey.Values)
            list.Sort((a, b) => a.CreatedAt.CompareTo(b.CreatedAt));

        // 3. Collect pending interaction cards per known requester member.
        var pendingByKey = new Dictionary<string, List<InteractionCardViewModel>>(StringComparer.Ordinal);
        foreach (var card in group.Items.OfType<InteractionCardViewModel>())
        {
            if (!card.IsPending || card.Requester is null) continue;
            RegisterMember(card.Requester);
            var key = ActivityBarViewModel.MemberKey(card.Requester);
            if (!pendingByKey.TryGetValue(key, out var list))
                pendingByKey[key] = list = [];
            list.Add(card);
        }

        // 4. Index live ActivityRowViewModel per member key.
        var activityByKey = new Dictionary<string, ActivityRowViewModel>(StringComparer.Ordinal);
        foreach (var row in group.Activity.AllRows)
        {
            activityByKey[row.Key] = row;
            if (row.Member is not null) RegisterMember(row.Member);
        }

        // 5. Determine active friends in this branch and update/create their persistent activity bubbles.
        var resolver = group.TurnAnchorResolver;
        var activeKeys = new HashSet<string>(StringComparer.Ordinal);
        var anchorsByAgentId = new Dictionary<Guid, Guid?>();
        var actionIdsByAgentId = new Dictionary<Guid, string?>();
        var bubblesByRootId = new Dictionary<Guid, List<FriendActivityBubbleViewModel>>();
        var replacedStandalone = new Dictionary<MessageItemViewModel, FriendActivityBubbleViewModel>(ReferenceEqualityComparer.Instance);
        var suppressedTopLevel = new HashSet<MessageItemViewModel>(ReferenceEqualityComparer.Instance);
        var tailBubbles = new List<FriendActivityBubbleViewModel>();
        var hostedPendingCards = new HashSet<InteractionCardViewModel>(ReferenceEqualityComparer.Instance);
        var bubbleInputsByKey = new Dictionary<string, (
            List<MessageItemViewModel> History,
            List<MessageItemViewModel> CurrentRound,
            List<InteractionCardViewModel> Pending,
            ActivityRowViewModel? Row,
            WorkPlanViewModel? Plan)>(StringComparer.Ordinal);

        foreach (var key in memberOrder)
        {
            var member = membersByKey[key];
            friendMessagesByKey.TryGetValue(key, out var msgs);
            msgs ??= [];
            pendingByKey.TryGetValue(key, out var pending);
            pending ??= [];
            activityByKey.TryGetValue(key, out var activityRow);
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
                || allBgForMember.Count > 0;

            if (!isActiveInBranch) continue;
            activeKeys.Add(key);

            if (!bubblesByKey.TryGetValue(key, out var bubble))
                bubblesByKey[key] = bubble = new FriendActivityBubbleViewModel(group, member, key);

            var attribution = resolver.ResolveAnchor(group, member, msgs, pending, activityRow);
            bubble.AnchorRootMessageId = attribution.AnchorRootMessageId;
            bubble.TriggerMessageId = attribution.SourceMessageId;
            bubble.UnloadedAnchorMessageId = attribution.UnloadedAnchorMessageId;
            bubble.ActionId = attribution.ActionId;
            if (member.AgentId is { } resolvedAgentId)
            {
                anchorsByAgentId[resolvedAgentId] = attribution.AnchorRootMessageId;
                actionIdsByAgentId[resolvedAgentId] = attribution.ActionId;
            }

            // Filter current-round messages strictly by real (MembershipId, ActionId) or proven wire root;
            // history browsing (< >) still keeps access to all branch messages of this friend.
            List<MessageItemViewModel> currentRoundMsgs;
            if (!string.IsNullOrEmpty(attribution.ActionId))
            {
                currentRoundMsgs = msgs.Where(m =>
                {
                    var ma = resolver.ResolveMessageAttribution(group, m);
                    return ma is not null
                        && string.Equals(ma.ActionId, attribution.ActionId, StringComparison.Ordinal)
                        && (attribution.MembershipId is null || ma.MembershipId is null || ma.MembershipId == attribution.MembershipId);
                }).ToList();
            }
            else if (attribution.AnchorRootMessageId is { } wireRoot)
            {
                currentRoundMsgs = msgs.Where(m => resolver.ResolveMessageAttribution(group, m)?.AnchorRootMessageId == wireRoot).ToList();
            }
            else if (isActivelyWorking)
            {
                // Live active turn lacking confirmed attribution: never pull earlier messages into this new round.
                currentRoundMsgs = [];
            }
            else
            {
                // Idle unattributed / legacy friend: include only unattributed messages (never claim attributed rounds).
                currentRoundMsgs = msgs.Where(m => resolver.ResolveMessageAttribution(group, m) is null).ToList();
            }

            // Keep pending cards matching the current round (or unattributed so no pending card is ever lost);
            // pending cards explicitly attributed to an earlier round stay visible at their original position.
            List<InteractionCardViewModel> bubblePending;
            if (!string.IsNullOrEmpty(attribution.ActionId))
            {
                bubblePending = pending.Where(card =>
                {
                    var ca = resolver.ResolveMessageAttribution(group, card.MessageId);
                    if (ca is null) return true;
                    return string.Equals(ca.ActionId, attribution.ActionId, StringComparison.Ordinal)
                        && (attribution.MembershipId is null || ca.MembershipId is null || ca.MembershipId == attribution.MembershipId);
                }).ToList();
            }
            else
            {
                bubblePending = pending;
            }
            foreach (var card in bubblePending) hostedPendingCards.Add(card);

            // Exclude background tasks proven to belong to a different round/action so old work never bleeds into a new turn.
            var bubbleBg = allBgForMember.Where(task =>
            {
                var ta = resolver.ResolveBackgroundTaskAttribution(group, task);
                if (ta is null) return true;
                if (!string.IsNullOrEmpty(attribution.ActionId) && !string.IsNullOrEmpty(ta.ActionId))
                    return string.Equals(ta.ActionId, attribution.ActionId, StringComparison.Ordinal);
                if (attribution.AnchorRootMessageId is { } currentRoot && ta.AnchorRootMessageId is { } taskRoot)
                    return currentRoot == taskRoot;
                if (isActivelyWorking && !attribution.IsConfirmed && ta.IsConfirmed)
                    return false;
                return true;
            }).ToList();

            var effectivePlan = isActivelyWorking && rawPlan is { IsLastKnown: true } ? null : rawPlan;
            bubbleInputsByKey[key] = (msgs, currentRoundMsgs, bubblePending, activityRow, effectivePlan);
            bubble.UpdateState(msgs, currentRoundMsgs, bubblePending, activityRow, effectivePlan, bubbleBg);

            var hasLiveActivityState = bubblePending.Count > 0
                || isActivelyWorking
                || activityRow is { HasTurn: true } or { HasWorkspaceWarning: true } or { IsStopped: true } or { IsRecord: true }
                || effectivePlan is not null
                || bubbleBg.Count > 0;

            if (attribution.AnchorRootMessageId is { } rootId)
            {
                bubble.ReplacedStandaloneMessage = null;
                // If this friend is completely idle (no live work/pending/plan/background/turn) and their
                // current message is already visibly rendered as a flat reply inside this expanded thread,
                // skip emitting a duplicate idle activity bubble beneath the expanded replies.
                var hostedInExpandedThread = !hasLiveActivityState
                    && bubble.CurrentMessage is { IsReply: true } currentReply
                    && group.InlineThreads.Any(t => t.Root.MessageId == rootId
                        && t.Root.IsThreadExpanded
                        && t.Replies.Contains(currentReply));
                if (!hostedInExpandedThread)
                {
                    if (!bubblesByRootId.TryGetValue(rootId, out var anchoredList))
                        bubblesByRootId[rootId] = anchoredList = [];
                    anchoredList.Add(bubble);

                    // Suppress ONLY top-level messages proven to belong to this SAME anchored round;
                    // earlier-round messages and unattributed messages ALWAYS stay at their real timeline positions.
                    foreach (var friendMsg in currentRoundMsgs)
                    {
                        if (friendMsg.IsReply || friendMsg.ShowsThreadArea) continue;
                        suppressedTopLevel.Add(friendMsg);
                    }
                }
            }
            else if (isActivelyWorking)
            {
                // Unattributed (or unloaded-anchor) live turn: NEVER anchor to an older root and NEVER
                // steal/replace an earlier standalone message. Prior history stays at its real position.
                bubble.ReplacedStandaloneMessage = null;
                tailBubbles.Add(bubble);
            }
            else
            {
                // Idle unattributed / unloaded-anchor record: occupy only the exact chronological slot of the
                // latest unattributed (or unloaded-anchor) standalone message, never guessing a user root.
                var latestStandalone = group.Items.OfType<MessageItemViewModel>()
                    .LastOrDefault(item => !item.IsReply && !item.IsMine && !item.ShowsThreadArea && item.Author is not null
                        && ActivityBarViewModel.MemberKey(item.Author) == key
                        && resolver.ResolveMessageAttribution(group, item) is not { AnchorRootMessageId: not null });
                if (latestStandalone is not null)
                {
                    bubble.ReplacedStandaloneMessage = latestStandalone;
                    replacedStandalone[latestStandalone] = bubble;
                }
                else if (hasLiveActivityState)
                {
                    bubble.ReplacedStandaloneMessage = null;
                    tailBubbles.Add(bubble);
                }
                else
                {
                    bubble.ReplacedStandaloneMessage = null;
                }
            }
        }

        // Remove bubbles for members no longer active in this branch.
        foreach (var staleKey in bubblesByKey.Keys.Where(k => !activeKeys.Contains(k)).ToArray())
        {
            bubblesByKey[staleKey].Detach();
            bubblesByKey.Remove(staleKey);
        }

        // 6. Resolve old-round running background tasks still attached to earlier roots using exact (branch, membership, session, task).
        var oldRoundTasks = resolver.ResolveOldRoundBackgroundTasks(group, anchorsByAgentId, actionIdsByAgentId);
        var oldRoundByAnchorId = new Dictionary<Guid, List<BackgroundTaskItemViewModel>>();
        var oldRoundTaskKeys = new HashSet<BackgroundTaskKey>();
        foreach (var attachment in oldRoundTasks)
        {
            if (!oldRoundByAnchorId.TryGetValue(attachment.AnchorRootMessageId, out var list))
                oldRoundByAnchorId[attachment.AnchorRootMessageId] = list = [];
            list.Add(attachment.Task);
            oldRoundTaskKeys.Add(attachment.Task.Key);
        }

        // Exclude old-round tasks from the new round's bubble so they don't bleed across rounds.
        if (oldRoundTaskKeys.Count > 0)
        {
            foreach (var bubble in bubblesByKey.Values)
            {
                if (bubble.BackgroundTasks.Any(task => oldRoundTaskKeys.Contains(task.Key))
                    && bubbleInputsByKey.TryGetValue(bubble.MemberKey, out var inputs))
                {
                    var filtered = bubble.BackgroundTasks.Where(task => !oldRoundTaskKeys.Contains(task.Key)).ToList();
                    bubble.UpdateState(inputs.History, inputs.CurrentRound, inputs.Pending, inputs.Row, inputs.Plan, filtered);
                }
            }
        }

        foreach (var staleRoot in oldRoundByRoot.Keys.Where(id => !oldRoundByAnchorId.ContainsKey(id)).ToArray())
            oldRoundByRoot.Remove(staleRoot);

        // 7. Build the ordered ChatItems projection from GroupViewModel.TimelineItems (skipping raw replies,
        //    which are emitted flat under their root with a FlatThreadBarViewModel).
        var next = new List<ChatItemViewModel>(group.TimelineItems.Count + bubblesByKey.Count + 8);
        var usedRoots = new HashSet<MessageItemViewModel>(ReferenceEqualityComparer.Instance);
        var threadReplyRefs = new HashSet<ChatItemViewModel>(
            group.InlineThreads.SelectMany(t => t.Replies),
            ReferenceEqualityComparer.Instance);

        foreach (var row in group.TimelineItems)
        {
            if (row is MessageItemViewModel { IsReply: true } || threadReplyRefs.Contains(row)) continue;
            if (row is HistoryEdgeViewModel { IsThreadEdge: true }) continue;

            if (row is InteractionCardViewModel card && hostedPendingCards.Contains(card))
                continue;

            if (row is MessageItemViewModel suppressedMsg && suppressedTopLevel.Contains(suppressedMsg))
                continue;

            var anchorId = AnchorIdOf(row);

            if (row is MessageItemViewModel msg && replacedStandalone.TryGetValue(msg, out var standaloneBubble))
            {
                next.Add(standaloneBubble);
            }
            else
            {
                next.Add(row);
            }

            // Emit flat thread summary bar + flat replies (expanded or recent preview).
            if (row is MessageItemViewModel rootMsg && rootMsg.ShowsThreadArea)
            {
                usedRoots.Add(rootMsg);
                if (!threadBarsByRoot.TryGetValue(rootMsg, out var bar))
                    threadBarsByRoot[rootMsg] = bar = new FlatThreadBarViewModel(rootMsg);

                List<ChatItemViewModel>? previewItems = null;
                if (!rootMsg.IsThreadExpanded && rootMsg.InlineThread is { HasReplies: true } collapsedThread)
                {
                    var loadedReplies = collapsedThread.Replies.OfType<MessageItemViewModel>().ToList();
                    var totalKnown = rootMsg.ReplyCount ?? loadedReplies.Count;
                    // Show the recent-3 preview when folding hides older replies (> 3);
                    // folding a small thread (<= 3 replies) collapses all replies cleanly.
                    if (totalKnown > DefaultCollapsedPreviewCount)
                    {
                        var anchoredCurrentIds = anchorId is { } aid && bubblesByRootId.TryGetValue(aid, out var anchored)
                            ? anchored.Select(b => b.CurrentMessage?.MessageId).OfType<Guid>().ToHashSet()
                            : null;
                        previewItems = loadedReplies
                            .TakeLast(DefaultCollapsedPreviewCount)
                            .Where(r => anchoredCurrentIds is null || r.MessageId is not { } rid || !anchoredCurrentIds.Contains(rid))
                            .Cast<ChatItemViewModel>()
                            .ToList();
                    }
                }

                bar.Refresh(previewItems?.Count ?? 0);
                next.Add(bar);

                if (rootMsg.IsThreadExpanded && rootMsg.InlineThread is { } openThread)
                {
                    foreach (var reply in openThread.Replies)
                        next.Add(reply);
                }
                else if (previewItems is { Count: > 0 })
                {
                    next.AddRange(previewItems);
                }
            }

            // Emit old-round running background tasks anchored to this root.
            if (anchorId is { } oldAnchor && oldRoundByAnchorId.TryGetValue(oldAnchor, out var runningOldTasks))
            {
                if (!oldRoundByRoot.TryGetValue(oldAnchor, out var oldVm))
                    oldRoundByRoot[oldAnchor] = oldVm = new OldRoundActivityViewModel(oldAnchor);
                oldVm.Sync(runningOldTasks);
                next.Add(oldVm);
            }

            // Emit active friend bubbles anchored beneath this root.
            if (anchorId is { } rootKey && bubblesByRootId.TryGetValue(rootKey, out var anchoredBubbles))
            {
                foreach (var bubble in anchoredBubbles)
                    next.Add(bubble);
            }
        }

        // Emit tail bubbles (active friends with no messages yet and no resolved root anchor).
        foreach (var tail in tailBubbles)
            next.Add(tail);

        foreach (var staleRoot in threadBarsByRoot.Keys.Where(r => !usedRoots.Contains(r)).ToArray())
            threadBarsByRoot.Remove(staleRoot);

        SyncCollection(next);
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
            // Remove items no longer present first so indices stay compact before any tail append.
            var nextSet = new HashSet<ChatItemViewModel>(next, ReferenceEqualityComparer.Instance);
            for (var i = items.Count - 1; i >= 0; i--)
            {
                if (!nextSet.Contains(items[i]))
                    items.RemoveAt(i);
            }

            // If a new item (including a FriendActivityBubbleViewModel migrating forward to a newer turn)
            // now occupies the tail, detach it from any earlier position first so it lands via a genuine
            // tail Add notification (allowing ChatScroll to follow end / increment UnseenCount accurately).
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
