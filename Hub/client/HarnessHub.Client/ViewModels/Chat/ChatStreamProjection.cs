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
    private readonly Dictionary<string, FriendActivityBubbleViewModel> memberStatusByKey = new(StringComparer.Ordinal);
    private Dictionary<Guid, MessageItemViewModel> displayParents = [];
    internal event Action? DisplayParentsChanged;
    private readonly List<(MessageItemViewModel Root, int Start, int End)> expandedThreads = [];
    private readonly record struct LiveState(Guid? Membership, string? Action, bool Working, bool Turn, string? Outcome);
    private readonly Dictionary<MemberViewModel, LiveState> liveState = [];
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

    // Match the exact old DTO. A missed page, detached feed or new activity
    // requires resolving the live turns again, but doesn't move any messages.
    internal void RefreshActivities(IReadOnlyDictionary<TimelineActivityView, TimelineActivityView>? revisions)
    {
        if (disposed) return;
        if (rebuilding || revisions is not { Count: > 0 } || CurrentBranchId() != trackedBranchId
            || group.TurnAnchorResolver != group.DefaultTurnAnchorResolver)
        {
            Rebuild(activitiesOnly: true);
            return;
        }

        var affected = new List<FriendActivityBubbleViewModel>();
        var matched = 0;
        foreach (var bubble in bubblesByKey.Values)
        {
            if (bubble.IsHistoricalSnapshot) continue;
            if (bubble.ActionId is null || DefaultFriendTurnAnchorResolver.ActiveActionOf(group, bubble.Member) != bubble.ActionId)
            {
                Rebuild(activitiesOnly: true);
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
            Rebuild(activitiesOnly: true);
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
    private LiveState StateOf(MemberViewModel member, ActivityRowViewModel row)
    {
        var receiver = member.Receiver;
        var action = DefaultFriendTurnAnchorResolver.ActiveActionOf(group, member);
        var working = !receiver.IsCurrentTurnEnded && !receiver.IsStopped
            && (action is not null || receiver.IsResponding || receiver.IsRetrying || (!receiver.HasReport && row.IsWorking));
        return new(member.MembershipId, action, working, row.HasTurn || row.HasWorkspaceWarning,
            action is null ? receiver.LastOutcome?.ActionId : null);
    }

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
            if (row.Member is { } member && (row.StatusBar is null || !liveState.TryGetValue(member, out var previous)
                || previous != StateOf(member, row) || row.LiveActivity?.CanResolveDeferredPlan == true))
            {
                Rebuild();
                return;
            }
    }

    private void OnWorkChanged(WorkChange change) => Rebuild(activitiesOnly: true);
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
        // RefreshMemberSummary also announces DirectFriend on every status report.
        // The final roster and turn state arrive together via Activity.HasRows above.
        if (args.PropertyName is nameof(GroupViewModel.Members)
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
        var detached = new HashSet<FriendActivityBubbleViewModel>(ReferenceEqualityComparer.Instance);
        foreach (var bubble in bubblesByKey.Values)
            if (detached.Add(bubble)) bubble.Detach();
        foreach (var bubble in memberStatusByKey.Values)
            if (detached.Add(bubble)) bubble.Detach();
        bubblesByKey.Clear();
        memberStatusByKey.Clear();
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

    private void Rebuild(bool messageAppended = false, bool activitiesOnly = false)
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
                if (activitiesOnly && !suppress && !group.IsHistoryLoading && !isHistoryPrepend
                    && CurrentBranchId() == trackedBranchId && group.TurnAnchorResolver == group.DefaultTurnAnchorResolver)
                    RefreshMemberActivities(DefaultFriendTurnAnchorResolver.BuildMessageIndex(group), reuseUnchanged: true);
                else
                    RebuildCore(suppress || group.IsHistoryLoading || isHistoryPrepend, isHistoryPrepend, messageAppended);
                // Reentrant requests can include a message or thread change.
                messageAppended = activitiesOnly = false;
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
        var threadByReply = new Dictionary<ChatItemViewModel, ThreadViewModel>(ReferenceEqualityComparer.Instance);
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
            foreach (var reply in thread.Replies)
            {
                threadByReply.TryAdd(reply, thread);
                if (reply is MessageItemViewModel { MessageId: { } replyId } message) messageIndex[replyId] = message;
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
        if (group.Background.Items.Count == 0 && activity.SubagentTasks.Count == 0) return [];

        // This bubble belongs to one turn. A shorter background page must not erase its
        // menu, but a later, confirmed attribution to another turn takes precedence.
        var previous = activity.SubagentTasks.ToDictionary(task => task.Key);
        var result = new List<BackgroundTaskItemViewModel>();
        foreach (var task in group.Background.Items)
        {
            if (!task.IsSubagent || task.Owner.AgentId != agent
                || member.MembershipId is { } membership && task.Key.MembershipId != membership
                || trackedBranchId is { } branch && task.Key.BranchId != branch) continue;

            var known = previous.Remove(task.Key);
            if (BelongsToTurn(task, known)) result.Add(task);
        }
        foreach (var task in previous.Values)
            if (BelongsToTurn(task, known: true)) result.Add(task);
        return result.ToArray();

        bool BelongsToTurn(BackgroundTaskItemViewModel task, bool known)
        {
            var action = group.TurnAnchorResolver.ResolveBackgroundTaskAttribution(group, task, index)?.ActionId;
            if (action is not null) return action == activity.ActionId;
            return known || task.IsLiveRunning && (member.Receiver.ActiveTurn is not { } turn
                || task.Row.Source.Task.StartedAt >= turn.StartedAt);
        }
    }

    private void RefreshMemberActivities(Dictionary<Guid, MessageItemViewModel> messageIndex, bool reuseUnchanged)
    {
        var resolver = group.TurnAnchorResolver;
        var activeKeys = new HashSet<string>(StringComparer.Ordinal);
        var currentRowKeys = new HashSet<string>(StringComparer.Ordinal);
        var pending = group.Items.OfType<InteractionCardViewModel>()
            .Where(card => card.IsPending && card.Requester is not null)
            .ToLookup(card => ActivityBarViewModel.MemberKey(card.Requester!));
        var snapshots = resolver.GetSnapshots(group);
        liveState.Clear();

        foreach (var row in group.Activity.AllRows)
        {
            if (row.Member is not { } member) continue;
            currentRowKeys.Add(row.Key);
            var state = liveState[member] = StateOf(member, row);
            var cards = pending[row.Key].ToArray();
            var rawPlan = member.AgentId is { } workAgentId ? group.Work.FindPlan(workAgentId) : null;
            var workSessionKey = rawPlan?.SessionKey;

            if (!memberStatusByKey.TryGetValue(row.Key, out var statusBubble))
                memberStatusByKey[row.Key] = statusBubble = new FriendActivityBubbleViewModel(group, member, row.Key, $"status:{row.Key}", isMemberStatusBar: true);
            else if (!ReferenceEquals(statusBubble.Member, member))
                statusBubble.RebindMember(member);
            row.StatusBar = statusBubble;

            if (!state.Working && !state.Turn && cards.Length == 0)
            {
                row.LiveActivity = null;
                statusBubble.SyncIdleStatus(row, workSessionKey);
                continue;
            }

            // No previous publication is a fallback for a new live turn.
            var attr = resolver.ResolveAnchor(group, member, [], cards, row, messageIndex);
            // Branch changes clear the projection. Retries of the same action can change execution IDs.
            var key = $"live:{row.Key}:{state.Membership}:{attr.ActionId ?? "working"}";
            activeKeys.Add(key);
            bubblesByKey.TryGetValue(key, out var existingActive);
            var activity = statusBubble;
            // A new message or attribution can resolve a previously unloaded anchor.
            var sameTurn = reuseUnchanged && ReferenceEquals(existingActive, activity) && !activity.IsIdleStatus
                && activity.Member == member
                && row.LiveActivity == activity && activity.ActivityRow == row && activity.ActionId == attr.ActionId
                && activity.AnchorRootMessageId == attr.AnchorRootMessageId && activity.TriggerMessageId == attr.SourceMessageId
                && activity.UnloadedAnchorMessageId == attr.UnloadedAnchorMessageId;
            bubblesByKey[key] = activity;

            var priorPlan = row.LiveActivity is { } priorBubble && priorBubble.Plan == rawPlan ? priorBubble : null;
            var priorActionId = priorPlan?.ActionId;
            activity.PrepareActiveRound(row, attr.ActionId, member.Receiver.ActiveTurn?.ExecutionId, workSessionKey);
            activity.ActionId = attr.ActionId;
            activity.AnchorRootMessageId = attr.AnchorRootMessageId;
            activity.TriggerMessageId = attr.SourceMessageId;
            activity.UnloadedAnchorMessageId = attr.UnloadedAnchorMessageId;
            var plan = rawPlan?.IsLastKnown == true ? null : rawPlan;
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
            if (state.Action is not null)
            {
                if (plan?.PlanUpdatedAt is { } version)
                    planAction ??= snapshots.FirstOrDefault(s => s.Attribution.MembershipId == member.MembershipId
                        && s.Plan?.PlanUpdatedAt == version)?.Attribution.ActionId;
                if (plan is not null && priorActionId is not null && !string.Equals(priorActionId, attr.ActionId, StringComparison.Ordinal))
                    planAction ??= priorActionId;
                plan = activity.ResolveRoundPlan(plan, planAction);
            }
            var tasks = SubagentsFor(activity, messageIndex);
            if (sameTurn && cards.Length == 0 && !activity.HasPendingInteractions
                && activity.Plan == plan && ReferenceEquals(activity.DurableSnapshot, snapshot)
                && activity.HasSameBackgroundTasks(tasks) && activity.HasSameToolActivity(tools))
                continue;

            activity.UpdateState([], [], cards, row, plan, tasks, false, messageIndex, snapshot, tools,
                deferDisplayNotification: true);
            row.LiveActivity = activity;
            activity.PublishDisplay();
        }

        foreach (var staleRowKey in memberStatusByKey.Keys.Where(k => !currentRowKeys.Contains(k)).ToArray())
        {
            memberStatusByKey[staleRowKey].Detach();
            memberStatusByKey.Remove(staleRowKey);
        }

        var retainedStatus = memberStatusByKey.Values.ToHashSet(ReferenceEqualityComparer.Instance);
        foreach (var key in bubblesByKey.Keys.Where(k => !activeKeys.Contains(k)).ToArray())
        {
            var bubble = bubblesByKey[key];
            bubblesByKey.Remove(key);
            if (!retainedStatus.Contains(bubble)) bubble.Detach();
        }
    }

    private void ArrangeConversations(
        Dictionary<ChatItemViewModel, ThreadViewModel> threads,
        bool isHistoryPrepend)
    {
        var previousParents = displayParents;
        displayParents = [];
        expandedThreads.Clear();
        var children = new Dictionary<MessageItemViewModel, List<ChatItemViewModel>>();
        foreach (var (reply, thread) in threads)
        {
            if (reply is MessageItemViewModel { MessageId: { } id } && !displayParents.TryAdd(id, thread.Root)) continue;
            if (!children.TryGetValue(thread.Root, out var list)) children[thread.Root] = list = [];
            list.Add(reply);
        }

        static DateTimeOffset TimeOf(ChatItemViewModel row) => row switch
        {
            HistoryEdgeViewModel => DateTimeOffset.MinValue,
            DayDividerViewModel day => new DateTimeOffset(day.Date),
            SystemEventViewModel system => system.CreatedAt,
            ApprovalRunViewModel { Cards.Count: > 0 } run => run.Cards[0].CreatedAt,
            _ => GroupViewModel.CreatedAtOf(row) ?? DateTimeOffset.MaxValue
        };

        // TimelineItems already contains open thread slices. Sort only the top-level
        // rows here, then insert each slice once, directly below its own header.
        var roots = new List<ChatItemViewModel>(group.TimelineItems.Count);
        var lastTime = DateTimeOffset.MinValue;
        var needsSort = false;
        foreach (var row in group.TimelineItems)
        {
            if (row is MessageItemViewModel { IsReply: true } or HistoryEdgeViewModel { IsThreadEdge: true }
                || threads.ContainsKey(row)) continue;
            roots.Add(row);
            var time = TimeOf(row);
            needsSort |= time < lastTime;
            lastTime = time;
        }

        var sideSources = group.Branches?.SideQuestions.Select(item => item.SideQuestionSourceMessageId).Where(id => id.HasValue).ToHashSet();
        var next = new List<ChatItemViewModel>(group.TimelineItems.Count);
        var usedRoots = new HashSet<MessageItemViewModel>();

        void EmitRow(ChatItemViewModel row, MessageItemViewModel? parent)
        {
            row.IsChatChild = parent is not null && (row is MessageItemViewModel || row.IsChatCard);
            if (row is MessageItemViewModel message)
            {
                message.ChatRoot = parent;
                var previous = next.LastOrDefault() as MessageItemViewModel;
                message.IsGroupStart = previous?.ChatRoot != parent || GroupViewModel.StartsGroup(previous, message);
            }
            var index = next.Count;
            next.Add(row);
            if (row is MessageItemViewModel root && (parent is null || sideSources?.Contains(root.MessageId) == true))
                EmitThread(root, index);
            if (row.CardThreadRoots is { } cardRoots)
                foreach (var cardRoot in cardRoots) EmitThread(cardRoot, index);
        }

        void EmitThread(MessageItemViewModel root, int rootIndex)
        {
            children.TryGetValue(root, out var replies);
            var hasSideQuestions = sideSources?.Contains(root.MessageId) == true;
            var hasReplies = replies is not null || root.ShowsThreadArea;
            if ((!hasReplies && !hasSideQuestions) || !usedRoots.Add(root)) return;

            // Stable ordering keeps simultaneous replies in their original thread order.
            var ordered = replies?.OrderBy(TimeOf).ToArray() ?? [];
            var expanded = root.IsThreadExpanded;
            if (root.InlineThread is not { TimelineRoot: not MessageItemViewModel })
            {
                if (!threadBarsByRoot.TryGetValue(root, out var bar))
                    threadBarsByRoot[root] = bar = new FlatThreadBarViewModel(root);
                bar.Refresh(ordered.OfType<MessageItemViewModel>().ToArray(), hasReplies, hasSideQuestions);
                next.Add(bar);
                expanded = bar.IsExpanded;
            }
            if (!expanded)
            {
                foreach (var reply in ordered) reply.IsNew = false;
                return;
            }
            foreach (var reply in ordered) EmitRow(reply, root);
            if (ordered.Length > 0) expandedThreads.Add((root, rootIndex, next.Count - 1));
        }

        IEnumerable<ChatItemViewModel> orderedRoots = needsSort ? roots.OrderBy(TimeOf) : roots;
        foreach (var row in orderedRoots) EmitRow(row, null);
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

            var heldReplyMove = false;
            for (var index = 0; index < next.Count; index++)
            {
                var nextItem = next[index];
                if (index < items.Count && ReferenceEquals(items[index], nextItem)) continue;
                var existing = items.IndexOf(nextItem);
                if (existing > index)
                {
                    // A confirmed timestamp can move a reply across the viewport.
                    // Capture the reader before the first container is recycled.
                    if (!heldReplyMove && nextItem.IsChatChild)
                    {
                        items.RequestPreserveViewport();
                        heldReplyMove = true;
                    }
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
