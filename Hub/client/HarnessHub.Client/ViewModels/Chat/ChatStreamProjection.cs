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
/// Public messages and cards always belong to the timeline. Live turn details
/// are published separately to the existing member rows.
/// </summary>
public sealed class ChatStreamProjection : IDisposable
{
    public const int DefaultCollapsedPreviewCount = 0;

    private sealed class ChatItemCollection : ObservableCollection<ChatItemViewModel>, ChatScroll.IScrollAnchorPolicy, IChatItemMotionSource
    {
        public bool SuppressInsertHold { get; set; }
        public bool IsPrependingHistory { get; set; }
        public event Action<int?>? PreserveViewportRequested;
        public event Action<ChatItemViewModel>? ItemRemoving;
        public event Action<ChatItemArrival>? ItemArrived;
        public event Action? AnimationsCanceled;
        public void RequestPreserveViewport(int? insertedAt = null) => PreserveViewportRequested?.Invoke(insertedAt);
        public void RaiseItemRemoving(ChatItemViewModel item) => ItemRemoving?.Invoke(item);
        public void RaiseItemArrived(ChatItemArrival arrival) => ItemArrived?.Invoke(arrival);
        public void CancelAnimations() => AnimationsCanceled?.Invoke();
    }

    private readonly GroupViewModel group;
    private readonly ChatItemCollection items = [];
    private readonly Dictionary<string, FriendActivityBubbleViewModel> bubblesByKey = new(StringComparer.Ordinal);
    private Dictionary<Guid, MessageItemViewModel> displayParents = [];
    internal event Action? DisplayParentsChanged;
    private readonly List<(MessageItemViewModel Root, int Start, int End)> expandedThreads = [];
    private readonly Dictionary<MemberViewModel, (string? Action, bool Working, bool Turn)> liveState = [];
    private readonly Dictionary<MessageItemViewModel, FlatThreadBarViewModel> threadBarsByRoot = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<InteractionCardViewModel> observedCards = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<MessageItemViewModel> observedRoots = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<ThreadViewModel> observedThreads = new(ReferenceEqualityComparer.Instance);

    private Guid? trackedBranchId;
    private bool rebuilding;
    private bool pendingRebuild;
    private bool pendingHistoryPrepend;
    private bool activityRowsChanged;
    private bool disposed;
    private bool suppressAnimationsForRebuild = true;
    private bool suppressAnimations;

    public ChatStreamProjection(GroupViewModel group)
    {
        this.group = group;
        trackedBranchId = CurrentBranchId();

        group.TimelineItems.CollectionChanged += OnSourceCollectionChanged;
        group.Items.CollectionChanged += OnSourceCollectionChanged;
        group.HistoryPrependCompleted += OnHistoryPrependCompleted;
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

    public void ResetForHistoryClear()
    {
        ResetBranchState();
        Rebuild();
    }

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
            }
        }

        return null;
    }

    private Guid? CurrentBranchId() =>
        group.Branches is { IsSupported: true } branches ? branches.ViewedBranchId : null;

    private void OnSourceCollectionChanged(object? sender, NotifyCollectionChangedEventArgs args)
    {
        if (group.IsPrependingHistory) return;
        // ApprovalRuns already mirrored ordinary appends into TimelineItems synchronously.
        // An approval can instead join an existing run without changing the timeline.
        if (ReferenceEquals(sender, group.Items) && args.Action == NotifyCollectionChangedAction.Add
            && args.NewItems is [MessageItemViewModel] && args.NewStartingIndex == group.Items.Count - 1) return;
        Rebuild(messageAppended: ReferenceEquals(sender, group.TimelineItems)
            && args.Action == NotifyCollectionChangedAction.Add && args.NewItems is [MessageItemViewModel { IsReply: false }]
            && args.NewStartingIndex == group.TimelineItems.Count - 1);
    }

    private void OnHistoryPrependCompleted()
    {
        pendingHistoryPrepend = true;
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
        // Only the member badges depend on background pages. Avoid rebuilding chat history.
        if (args.PropertyName is not (nameof(BackgroundTasksViewModel.Items) or null or "")
            || bubblesByKey.Count == 0) return;
        if (rebuilding || CurrentBranchId() != trackedBranchId)
        {
            Rebuild();
            return;
        }
        var index = DefaultFriendTurnAnchorResolver.BuildMessageIndex(group);
        foreach (var activity in bubblesByKey.Values)
            activity.RefreshSubagents(SubagentsFor(activity, index));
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
        suppressAnimationsForRebuild = true;
        items.CancelAnimations();
        foreach (var bubble in bubblesByKey.Values) bubble.Detach();
        bubblesByKey.Clear();
        displayParents.Clear();
        expandedThreads.Clear();
        liveState.Clear();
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

    private void Rebuild(bool messageAppended = false)
    {
        if (disposed) return;
        if (rebuilding)
        {
            pendingRebuild = true;
            return;
        }

        var suppress = suppressAnimationsForRebuild;
        suppressAnimationsForRebuild = false;
        rebuilding = true;
        try
        {
            do
            {
                pendingRebuild = false;
                var isHistoryPrepend = pendingHistoryPrepend || group.IsPrependingHistory;
                pendingHistoryPrepend = false;
                RebuildCore(suppress || group.IsHistoryLoading || isHistoryPrepend, isHistoryPrepend, messageAppended);
                messageAppended = false; // A reentrant refresh can have a different source.
                suppress |= group.IsHistoryLoading || isHistoryPrepend;
            }
            while (pendingRebuild && !disposed);
        }
        finally
        {
            rebuilding = false;
        }
    }

    private void RebuildCore(bool suppress, bool isHistoryPrepend, bool messageAppended)
    {
        suppressAnimations = suppress;
        var currentBranch = CurrentBranchId();
        if (currentBranch != trackedBranchId)
        {
            trackedBranchId = currentBranch;
            ResetBranchState();
        }

        SyncObservations();

        // The same index resolves live turn anchors and native thread parentage.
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

        RefreshMemberActivities(messageIndex, messageAppended && !suppress);
        ArrangeConversations(threadByReply, isHistoryPrepend);
    }

    private BackgroundTaskItemViewModel[] SubagentsFor(FriendActivityBubbleViewModel activity,
        IReadOnlyDictionary<Guid, MessageItemViewModel> index)
    {
        var member = activity.Member;
        if (member.AgentId is not { } agent) return [];
        return group.Background.Items.Where(task => task.IsSubagent && task.Owner.AgentId == agent
            && (member.MembershipId is null || task.Row.Source.MembershipId == member.MembershipId)
            && (trackedBranchId is null || task.Row.Source.BranchId == trackedBranchId)
            && (group.TurnAnchorResolver.ResolveBackgroundTaskAttribution(group, task, index)?.ActionId is not { } action
                ? task.IsLiveRunning : action == activity.ActionId)).ToArray();
    }
    private void RefreshMemberActivities(Dictionary<Guid, MessageItemViewModel> messageIndex, bool messageAppended)
    {
        var resolver = group.TurnAnchorResolver;
        var activeKeys = new HashSet<string>(StringComparer.Ordinal);
        var pending = group.Items.OfType<InteractionCardViewModel>()
            .Where(card => card.IsPending && card.Requester is not null)
            .ToLookup(card => ActivityBarViewModel.MemberKey(card.Requester!));
        var snapshots = resolver.GetSnapshots(group);
        liveState.Clear();

        foreach (var row in group.Activity.AllRows)
        {
            if (row.Member is not { } member) continue;
            var state = liveState[member] = StateOf(member, row);
            var cards = pending[row.Key].ToArray();
            var working = state.Working || (state.Action is not null
                && !member.Receiver.IsCurrentTurnEnded && !member.Receiver.IsStopped);
            if (!working && !state.Turn && cards.Length == 0) continue;

            // No previous publication is a fallback for a new live turn.
            var attr = resolver.ResolveAnchor(group, member, [], cards, row, messageIndex);
            var key = $"live:{row.Key}:{attr.ActionId ?? "working"}";
            activeKeys.Add(key);
            bubblesByKey.TryGetValue(key, out var activity);
            // The appended message can itself resolve a previously unloaded anchor.
            var sameTurn = messageAppended && activity is not null && activity.Member == member
                && row.LiveActivity == activity && activity.ActivityRow == row && activity.ActionId == attr.ActionId
                && activity.AnchorRootMessageId == attr.AnchorRootMessageId && activity.TriggerMessageId == attr.SourceMessageId
                && activity.UnloadedAnchorMessageId == attr.UnloadedAnchorMessageId;
            if (activity is null)
                bubblesByKey[key] = activity = new FriendActivityBubbleViewModel(group, member, row.Key, key);
            else if (!ReferenceEquals(activity.Member, member))
                activity.RebindMember(member);

            activity.ActionId = attr.ActionId;
            activity.AnchorRootMessageId = attr.AnchorRootMessageId;
            activity.TriggerMessageId = attr.SourceMessageId;
            activity.UnloadedAnchorMessageId = attr.UnloadedAnchorMessageId;
            var plan = member.AgentId is { } id ? group.Work.FindPlan(id) : null;
            if (plan?.IsLastKnown == true) plan = null;
            var tools = new List<TimelineActivityView>();
            string? planAction = null;
            if (group.TimelineActivities is { } feed && member.AgentId is { } agent)
            {
                foreach (var item in feed.Items)
                {
                    var view = item.View;
                    if (view.AgentId != agent) continue;
                    var owner = resolver.ResolveActivityAttribution(group, view, messageIndex);
                    if (owner is null || owner.MembershipId is { } membership && membership != member.MembershipId) continue;
                    if (view.Kind == "plan" && plan?.PlanUpdatedAt is { } version
                        && view.SessionKey == plan.SessionKey && view.PlanUpdatedAt == version)
                        planAction ??= owner.ActionId;
                    if (owner.ActionId is not null && owner.ActionId == attr.ActionId) tools.Add(view);
                }
            }

            var snapshot = attr.ActionId is null ? null : snapshots.FirstOrDefault(s =>
                s.Attribution.MembershipId == member.MembershipId && s.Attribution.ActionId == attr.ActionId);
            if (plan is not null && state.Action is not null)
            {
                if (plan.PlanUpdatedAt is { } version)
                    planAction ??= snapshots.FirstOrDefault(s => s.Attribution.MembershipId == member.MembershipId
                        && s.Plan?.PlanUpdatedAt == version)?.Attribution.ActionId;
                if (row.LiveActivity is { } prior && prior != activity && prior.Plan == plan)
                    planAction ??= prior.ActionId;
                plan = activity.ResolveRoundPlan(plan, planAction);
            }
            var tasks = SubagentsFor(activity, messageIndex);
            if (sameTurn && cards.Length == 0 && !activity.HasPendingInteractions
                && activity.Plan == plan && ReferenceEquals(activity.DurableSnapshot, snapshot)
                && activity.BackgroundTasks.SequenceEqual(tasks) && activity.HasSameToolActivity(tools))
                continue;

            activity.UpdateState([], [], cards, row, plan, tasks, false, messageIndex, snapshot, tools,
                deferDisplayNotification: true);
            row.LiveActivity = activity;
            activity.PublishDisplay();
        }

        foreach (var key in bubblesByKey.Keys.Where(k => !activeKeys.Contains(k)).ToArray())
        {
            bubblesByKey[key].Detach();
            bubblesByKey.Remove(key);
        }
    }

    private bool IsExpanded(MessageItemViewModel root) =>
        root.IsThreadExpanded || threadBarsByRoot.GetValueOrDefault(root)?.IsExpanded == true;

    private void ArrangeConversations(
        Dictionary<MessageItemViewModel, ThreadViewModel> threads,
        bool isHistoryPrepend = false)
    {
        // Only the native thread determines parentage. A steering receipt can
        // refer to a reply inside that thread, or even to an unrelated topic.
        var previousParents = displayParents;
        displayParents = [];
        expandedThreads.Clear();
        var children = new Dictionary<MessageItemViewModel, List<MessageItemViewModel>>();
        var grouped = new HashSet<ChatItemViewModel>();
        foreach (var (reply, thread) in threads)
        {
            if (reply.MessageId is { } id && !displayParents.TryAdd(id, thread.Root)) continue;
            if (!children.TryGetValue(thread.Root, out var list)) children[thread.Root] = list = [];
            list.Add(reply);
        }

        var sideSources = group.Branches?.SideQuestions.Select(item => item.SideQuestionSourceMessageId).Where(id => id.HasValue).ToHashSet();
        var next = new List<ChatItemViewModel>();
        var usedRoots = new HashSet<MessageItemViewModel>();
        var visible = new List<ChatItemViewModel>(group.TimelineItems.Count);
        // Determine visibility from the reply tree first. The tree does not dictate
        // placement: a reply to an earlier root can arrive after several later roots.
        void CollectThread(MessageItemViewModel root)
        {
            children.TryGetValue(root, out var replies);
            var hasSideQuestions = sideSources?.Contains(root.MessageId) == true;
            var hasReplies = replies is not null || root.ShowsThreadArea;
            if (!hasReplies && !hasSideQuestions) return;
            if (!usedRoots.Add(root)) return;
            var ordered = replies?.OrderBy(m => m.ChatTime).ToArray() ?? [];
            // A card already renders its own thread toggle. Only the replies need virtualized rows.
            if (root.InlineThread is { TimelineRoot: not MessageItemViewModel })
            {
                if (!root.IsThreadExpanded)
                {
                    foreach (var reply in ordered) reply.IsNew = false;
                    return;
                }
            }
            else
            {
                if (!threadBarsByRoot.TryGetValue(root, out var bar))
                    threadBarsByRoot[root] = bar = new FlatThreadBarViewModel(root);
                bar.Refresh(ordered, hasReplies, hasSideQuestions);
                if (!bar.IsExpanded)
                {
                    foreach (var reply in ordered) reply.IsNew = false;
                    return;
                }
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
                if (sideSources?.Contains(reply.MessageId) == true) CollectThread(reply);
            }
        }

        foreach (var row in group.TimelineItems)
        {
            if (row is MessageItemViewModel { IsReply: true } || row is HistoryEdgeViewModel { IsThreadEdge: true }) continue;
            if (grouped.Contains(row)) continue;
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

        static DateTimeOffset TimeOf(ChatItemViewModel row) => row switch
        {
            HistoryEdgeViewModel => DateTimeOffset.MinValue,
            DayDividerViewModel day => new DateTimeOffset(day.Date),
            SystemEventViewModel system => system.CreatedAt,
            ApprovalRunViewModel { Cards.Count: > 0 } run => run.Cards[0].CreatedAt,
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

        // A reply to an earlier root can arrive after several later roots.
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
            if (row.CardThreadRoots is { } cardRoots)
                foreach (var cardRoot in cardRoots) EmitHeader(cardRoot, rowIndex);
            if (row is MessageItemViewModel { ChatRoot: { } parent } && spans.TryGetValue(parent, out var span))
                spans[parent] = (span.Start, next.Count - 1);
        }
        foreach (var (root, span) in spans)
            if (span.End > span.Start) expandedThreads.Add((root, span.Start, span.End));
        foreach (var stale in threadBarsByRoot.Keys.Where(r => !usedRoots.Contains(r) && !children.ContainsKey(r)).ToArray())
            threadBarsByRoot.Remove(stale);
        SyncCollection(next, isHistoryPrepend);
        if (previousParents.Count != displayParents.Count
            || displayParents.Any(pair => previousParents.GetValueOrDefault(pair.Key) != pair.Value))
            DisplayParentsChanged?.Invoke();
    }

    private void SyncCollection(IReadOnlyList<ChatItemViewModel> next, bool isHistoryPrepend)
    {
        if (SameSequence(next)) return;

        if (isHistoryPrepend)
        {
            var firstDiff = 0;
            var shared = Math.Min(items.Count, next.Count);
            while (firstDiff < shared && ReferenceEquals(items[firstDiff], next[firstDiff])) firstDiff++;
            // Requested before mutation: existing items at index >= firstDiff (i.e. > firstDiff - 1) are shifted down.
            items.RequestPreserveViewport(firstDiff - 1);
        }

        var nextSet = new HashSet<ChatItemViewModel>(next, ReferenceEqualityComparer.Instance);
        var previousSuppress = items.SuppressInsertHold;
        var previousPrepending = items.IsPrependingHistory;
        items.SuppressInsertHold = true;
        items.IsPrependingHistory = isHistoryPrepend;
        try
        {
            for (var i = items.Count - 1; i >= 0; i--)
            {
                var candidate = items[i];
                if (nextSet.Contains(candidate)) continue;
                if (!suppressAnimations && candidate is MessageItemViewModel)
                    items.RaiseItemRemoving(candidate);
                items.RemoveAt(i);
            }

            for (var index = 0; index < next.Count; index++)
            {
                var nextItem = next[index];
                if (index < items.Count && ReferenceEquals(items[index], nextItem)) continue;
                var existing = items.IndexOf(nextItem);
                if (existing > index)
                {
                    items.Move(existing, index);
                    continue;
                }
                if (existing < 0 && TryTakeArrival(nextItem, out var arrival) && !suppressAnimations)
                    items.RaiseItemArrived(arrival);
                if (index == items.Count)
                {
                    items.SuppressInsertHold = false;
                    items.Add(nextItem);
                    items.SuppressInsertHold = true;
                }
                else
                {
                    items.Insert(index, nextItem);
                }
            }
            while (items.Count > next.Count)
            {
                var candidate = items[^1];
                if (!suppressAnimations && candidate is MessageItemViewModel)
                    items.RaiseItemRemoving(candidate);
                items.RemoveAt(items.Count - 1);
            }
        }
        finally
        {
            items.SuppressInsertHold = previousSuppress;
            items.IsPrependingHistory = previousPrepending;
        }
    }

    private bool SameSequence(IReadOnlyList<ChatItemViewModel> next)
    {
        if (items.Count != next.Count) return false;
        for (var index = 0; index < next.Count; index++)
            if (!ReferenceEquals(items[index], next[index])) return false;
        return true;
    }

    private bool TryTakeArrival(ChatItemViewModel item, out ChatItemArrival arrival)
    {
        arrival = default;
        switch (item)
        {
            case MessageItemViewModel message:
                var kind = message.IsReturnedFromActivity ? ChatItemArrivalKind.HandBack
                    : message.IsNew ? ChatItemArrivalKind.Enter
                    : (ChatItemArrivalKind?)null;
                message.IsNew = false;
                if (kind is not { } messageKind) return false;
                arrival = new(item, messageKind);
                return true;
            default:
                if (!item.IsNew) return false;
                item.IsNew = false;
                arrival = new(item, ChatItemArrivalKind.Enter);
                return true;
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        group.TimelineItems.CollectionChanged -= OnSourceCollectionChanged;
        group.Items.CollectionChanged -= OnSourceCollectionChanged;
        group.HistoryPrependCompleted -= OnHistoryPrependCompleted;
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
