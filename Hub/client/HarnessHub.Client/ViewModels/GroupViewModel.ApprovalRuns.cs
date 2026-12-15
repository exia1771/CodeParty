using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Contracts.Interactions;

namespace HarnessHub.Client.ViewModels;

public sealed partial class GroupViewModel
{
    private sealed class TimelineCollection : ObservableCollection<ChatItemViewModel>, ChatScroll.IScrollAnchorPolicy
    {
        public bool SuppressInsertHold { get; set; }
        public bool IsPrependingHistory { get; set; }
        public event Action<int?>? PreserveViewportRequested { add { } remove { } }
    }

    private readonly TimelineCollection timelineItems = [];
    public ObservableCollection<ChatItemViewModel> TimelineItems => timelineItems;
    private readonly HashSet<InteractionCardViewModel> observedApprovalCards = [];
    private readonly Dictionary<Guid, ApprovalRunViewModel> approvalRuns = [];
    private readonly Dictionary<ThreadViewModel, MessageItemViewModel> observedThreadRoots = [];
    private readonly Dictionary<ThreadViewModel, List<ChatItemViewModel>> projectedThreadItems = [];

    private void InitializeApprovalRuns()
    {
        Items.CollectionChanged += OnApprovalSourceChanged;
        RebuildApprovalRuns();
    }

    private static bool CanGroupApproval(ChatItemViewModel item) => item is InteractionCardViewModel
    {
        IsLoaded: true, IsToolApproval: true, IsPending: false,
        IsBusy: false, IsDeliveryProblem: false, ShowsRevokeOperationAction: false,
        HasApprovalSessionNotice: false, IsResetConfirmationVisible: false, Error: null
    };

    private static bool IsApprovalCard(ChatItemViewModel item) => item is InteractionCardViewModel { IsToolApproval: true };

    private void ObserveInlineThread(ThreadViewModel item)
    {
        if (observedThreadRoots.ContainsKey(item)) return;
        observedThreadRoots[item] = item.Root;
        item.Replies.CollectionChanged += OnInlineThreadRepliesChanged;
        item.PropertyChanged += OnInlineThreadPropertyChanged;
        item.Root.PropertyChanged += OnInlineThreadRootChanged;
        SyncInlineThreadSlice(item, suppressInsertHold: true);
    }

    private void UnobserveInlineThread(ThreadViewModel item)
    {
        if (observedThreadRoots.Remove(item, out var root))
        {
            root.PropertyChanged -= OnInlineThreadRootChanged;
        }
        item.Replies.CollectionChanged -= OnInlineThreadRepliesChanged;
        item.PropertyChanged -= OnInlineThreadPropertyChanged;
        RemoveProjectedThreadItems(item);
    }

    private void OnInlineThreadPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (sender is not ThreadViewModel item || !observedThreadRoots.ContainsKey(item)) return;
        if (args.PropertyName == nameof(ThreadViewModel.Root))
        {
            if (observedThreadRoots.TryGetValue(item, out var previous) && !ReferenceEquals(previous, item.Root))
            {
                previous.PropertyChanged -= OnInlineThreadRootChanged;
                observedThreadRoots[item] = item.Root;
                item.Root.PropertyChanged += OnInlineThreadRootChanged;
            }
            SyncInlineThreadSlice(item, suppressInsertHold: true);
        }
        else if (args.PropertyName == nameof(ThreadViewModel.TimelineRoot))
        {
            SyncInlineThreadSlice(item, suppressInsertHold: true);
        }
    }

    private void OnInlineThreadRootChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (sender is not MessageItemViewModel root) return;
        if (args.PropertyName is not (nameof(MessageItemViewModel.IsThreadExpanded) or nameof(MessageItemViewModel.IsThreadFolded)
            or nameof(MessageItemViewModel.InlineThread) or null or "")) return;
        foreach (var (item, trackedRoot) in observedThreadRoots)
        {
            if (ReferenceEquals(trackedRoot, root))
            {
                SyncInlineThreadSlice(item, suppressInsertHold: true);
                break;
            }
        }
    }

    private void OnInlineThreadRepliesChanged(object? sender, NotifyCollectionChangedEventArgs args)
    {
        ThreadViewModel? owner = null;
        foreach (var candidate in observedThreadRoots.Keys)
        {
            if (ReferenceEquals(candidate.Replies, sender))
            {
                owner = candidate;
                break;
            }
        }
        if (owner is null || !owner.Root.IsThreadExpanded) return;

        // Fast O(1) append when a single reply arrives at the end of an already-projected thread.
        if (args.Action == NotifyCollectionChangedAction.Add && args.NewItems?.Count == 1
            && args.NewStartingIndex == owner.Replies.Count - 1
            && !owner.IsPrepending
            && projectedThreadItems.TryGetValue(owner, out var projected)
            && projected.Count == owner.Replies.Count - 1)
        {
            var anchor = projected.Count > 0 ? projected[^1] : owner.TimelineRoot;
            var anchorIndex = timelineItems.IndexOf(anchor);
            if (anchorIndex >= 0)
            {
                var added = (ChatItemViewModel)args.NewItems[0]!;
                var previousSuppress = timelineItems.SuppressInsertHold;
                timelineItems.SuppressInsertHold = true;
                try
                {
                    timelineItems.Insert(anchorIndex + 1, added);
                    projected.Add(added);
                }
                finally { timelineItems.SuppressInsertHold = previousSuppress; }
                return;
            }
        }

        SyncInlineThreadSlice(owner, suppressInsertHold: !owner.IsPrepending);
    }

    private void RemoveProjectedThreadItems(ThreadViewModel item)
    {
        if (!projectedThreadItems.Remove(item, out var existing) || existing.Count == 0) return;
        for (var i = existing.Count - 1; i >= 0; i--)
        {
            var idx = timelineItems.IndexOf(existing[i]);
            if (idx >= 0) timelineItems.RemoveAt(idx);
        }
    }

    private void SyncInlineThreadSlice(ThreadViewModel item, bool suppressInsertHold)
    {
        var expanded = ContainsInlineThread(item) && item.Root.IsThreadExpanded;
        var rootIndex = expanded ? timelineItems.IndexOf(item.TimelineRoot) : -1;
        if (!expanded || rootIndex < 0)
        {
            RemoveProjectedThreadItems(item);
            return;
        }

        if (!projectedThreadItems.TryGetValue(item, out var existing))
        {
            existing = [];
            projectedThreadItems[item] = existing;
        }

        // If TimelineRoot moved or multiple threads share a card root, find the exact slice position.
        var desired = item.Replies;
        var sliceStart = rootIndex + 1;
        // Skip projected items of any earlier expanded thread sharing the same card TimelineRoot.
        foreach (var other in inlineThreads.Values)
        {
            if (ReferenceEquals(other, item)) break;
            if (ReferenceEquals(other.TimelineRoot, item.TimelineRoot) && projectedThreadItems.TryGetValue(other, out var otherProjected))
            {
                sliceStart += otherProjected.Count;
            }
        }

        // Remove stale items that no longer belong to this thread, or that sit outside its slice.
        var desiredSet = new HashSet<ChatItemViewModel>(desired, ReferenceEqualityComparer.Instance);
        for (var i = existing.Count - 1; i >= 0; i--)
        {
            var stale = existing[i];
            if (!desiredSet.Contains(stale))
            {
                var idx = timelineItems.IndexOf(stale);
                if (idx >= 0)
                {
                    timelineItems.RemoveAt(idx);
                    if (idx < sliceStart) sliceStart--;
                }
                existing.RemoveAt(i);
            }
        }

        var previousSuppress = timelineItems.SuppressInsertHold;
        timelineItems.SuppressInsertHold = suppressInsertHold;
        try
        {
            for (var i = 0; i < desired.Count; i++)
            {
                var target = sliceStart + i;
                var row = desired[i];
                if (target < timelineItems.Count && ReferenceEquals(timelineItems[target], row)) continue;
                var current = timelineItems.IndexOf(row);
                if (current >= 0)
                {
                    timelineItems.Move(current, current < target ? target - 1 : target);
                }
                else
                {
                    timelineItems.Insert(target, row);
                }
            }
        }
        finally
        {
            timelineItems.SuppressInsertHold = previousSuppress;
        }

        existing.Clear();
        existing.AddRange(desired);
    }

    internal bool TryGetExpandedThreadSpan(ThreadViewModel thread, out int rootIndex, out int lastIndex)
    {
        rootIndex = -1;
        lastIndex = -1;
        if (!thread.Root.IsThreadExpanded || !projectedThreadItems.TryGetValue(thread, out var projected) || projected.Count == 0)
            return false;
        rootIndex = timelineItems.IndexOf(thread.TimelineRoot);
        if (rootIndex < 0) return false;
        var last = timelineItems.IndexOf(projected[^1]);
        if (last <= rootIndex) return false;
        lastIndex = last;
        return true;
    }

    private void OnApprovalSourceChanged(object? sender, NotifyCollectionChangedEventArgs args)
    {
        if (IsPrependingHistory) return;
        // Ordinary append remains O(1); only the trailing approval segment needs regrouping.
        if (args.Action == NotifyCollectionChangedAction.Add && args.NewStartingIndex == Items.Count - 1 && args.NewItems?.Count == 1)
        {
            var added = (ChatItemViewModel)args.NewItems[0]!;
            ObserveApproval(added);
            if (!IsApprovalCard(added)) { timelineItems.Add(added); return; }
            if (projectedThreadItems.Count == 0)
            {
                // The common all-settled tail needs no timeline-wide scan or projection rebuild.
                if (CanGroupApproval(added) && timelineItems.LastOrDefault() is ApprovalRunViewModel trailing)
                {
                    trailing.Reset([.. trailing.Cards, (InteractionCardViewModel)added]);
                    RemapApprovalThread();
                    return;
                }
                var start = Items.Count - 1;
                while (start > 0 && IsApprovalCard(Items[start - 1])) start--;
                var cards = Items.Skip(start).Cast<InteractionCardViewModel>().ToArray();
                var next = new List<ChatItemViewModel>();
                AppendApprovalSegment(next, cards);
                var projectedStart = timelineItems.Count;
                while (projectedStart > 0 && (IsApprovalCard(timelineItems[projectedStart - 1]) || timelineItems[projectedStart - 1] is ApprovalRunViewModel)) projectedStart--;
                SyncApprovalProjection(next, projectedStart);
                RemapApprovalThread();
                return;
            }
        }
        RebuildApprovalRuns();
    }

    private void ObserveApproval(ChatItemViewModel item)
    {
        if (item is InteractionCardViewModel card && observedApprovalCards.Add(card)) card.PropertyChanged += OnApprovalChanged;
    }

    private void OnApprovalChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (string.IsNullOrEmpty(args.PropertyName) || args.PropertyName is nameof(InteractionCardViewModel.IsBusy)
            or nameof(InteractionCardViewModel.Error)) RebuildApprovalRuns();
    }

    private ApprovalRunViewModel GetApprovalRun(IReadOnlyList<InteractionCardViewModel> cards)
    {
        var key = cards[0].MessageId;
        if (!approvalRuns.TryGetValue(key, out var run)) approvalRuns[key] = run = new();
        run.Reset(cards);
        return run;
    }

    private void AppendApprovalSegment(List<ChatItemViewModel> projection, IReadOnlyList<InteractionCardViewModel> segment)
    {
        var settled = segment.Where(CanGroupApproval).ToArray();
        if (settled.Length >= 3) projection.Add(GetApprovalRun(settled));
        else projection.AddRange(settled);
        // Outstanding decisions and problems remain individually visible at the segment's end. Raw Items
        // stay chronological, and each partition retains that original relative order.
        projection.AddRange(segment.Where(card => !CanGroupApproval(card)));
    }

    private void RebuildApprovalRuns()
    {
        var current = Items.OfType<InteractionCardViewModel>().ToHashSet();
        foreach (var old in observedApprovalCards.Except(current).ToArray())
        {
            old.PropertyChanged -= OnApprovalChanged;
            observedApprovalCards.Remove(old);
        }
        foreach (var card in current) ObserveApproval(card);
        var topLevel = new List<ChatItemViewModel>();
        for (var index = 0; index < Items.Count;)
        {
            if (!IsApprovalCard(Items[index])) { topLevel.Add(Items[index++]); continue; }
            var segment = new List<InteractionCardViewModel>();
            while (index < Items.Count && IsApprovalCard(Items[index])) segment.Add((InteractionCardViewModel)Items[index++]);
            AppendApprovalSegment(topLevel, segment);
        }
        var used = topLevel.OfType<ApprovalRunViewModel>().Select(run => run.Cards[0].MessageId).ToHashSet();
        foreach (var key in approvalRuns.Keys.Where(key => !used.Contains(key)).ToArray()) approvalRuns.Remove(key);

        RemapApprovalThreads(topLevel);

        var next = new List<ChatItemViewModel>(topLevel.Count);
        var nextProjected = new Dictionary<ThreadViewModel, List<ChatItemViewModel>>();
        foreach (var row in topLevel)
        {
            next.Add(row);
            foreach (var open in inlineThreads.Values)
            {
                if (!open.Root.IsThreadExpanded || !ReferenceEquals(open.TimelineRoot, row) || open.Replies.Count == 0) continue;
                var list = new List<ChatItemViewModel>(open.Replies);
                next.AddRange(list);
                nextProjected[open] = list;
            }
        }

        var previousPrepending = timelineItems.IsPrependingHistory;
        timelineItems.IsPrependingHistory = IsPrependingHistory;
        try
        {
            SyncApprovalProjection(next);
        }
        finally
        {
            timelineItems.IsPrependingHistory = previousPrepending;
        }
        projectedThreadItems.Clear();
        foreach (var (key, list) in nextProjected) projectedThreadItems[key] = list;
    }

    private void SyncApprovalProjection(IReadOnlyList<ChatItemViewModel> next, int start = 0)
    {
        // Keep unaffected containers (and the scroll anchor) alive, including the prefix before a local append.
        for (var index = 0; index < next.Count; index++)
        {
            var target = start + index;
            if (target < timelineItems.Count && ReferenceEquals(timelineItems[target], next[index])) continue;
            var existing = timelineItems.IndexOf(next[index]);
            if (existing >= target) timelineItems.Move(existing, target);
            else timelineItems.Insert(target, next[index]);
        }
        while (timelineItems.Count > start + next.Count) timelineItems.RemoveAt(timelineItems.Count - 1);
    }

    private void RemapApprovalThread() => RemapApprovalThreads(timelineItems);

    private void RemapApprovalThreads(IReadOnlyList<ChatItemViewModel> rows)
    {
        foreach (var open in inlineThreads.Values)
        {
            var owner = rows.FirstOrDefault(row => row switch
            {
                ApprovalRunViewModel run => run.Cards.Any(card => card.MessageId == open.RootId),
                InteractionCardViewModel card => card.MessageId == open.RootId,
                DecisionCardViewModel card => card.MessageId == open.RootId,
                MessageItemViewModel message => !message.IsReply && message.MessageId == open.RootId,
                _ => false
            });
            if (owner is not null) open.TimelineRoot = owner;
        }
    }

    public (ChatItemViewModel Outer, ChatItemViewModel Target)? ResolveTimelineLocation(Guid messageId)
    {
        foreach (var row in timelineItems)
        {
            if (row is ApprovalRunViewModel run)
            {
                var card = run.Cards.FirstOrDefault(card => card.MessageId == messageId);
                if (card is null) continue;
                run.Expand();
                return (run, card);
            }
            if (row switch
            {
                MessageItemViewModel message => !message.IsReply && message.MessageId == messageId,
                InteractionCardViewModel card => card.MessageId == messageId,
                DecisionCardViewModel card => card.MessageId == messageId,
                _ => false
            }) return (row, row);
        }
        return null;
    }
}
