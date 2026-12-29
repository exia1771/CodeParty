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

    private void OnApprovalSourceChanged(object? sender, NotifyCollectionChangedEventArgs args)
    {
        if (IsPrependingHistory) return;
        // Ordinary append remains O(1); only the trailing approval segment needs regrouping.
        if (args.Action == NotifyCollectionChangedAction.Add && args.NewStartingIndex == Items.Count - 1 && args.NewItems?.Count == 1)
        {
            var added = (ChatItemViewModel)args.NewItems[0]!;
            ObserveApproval(added);
            if (!IsApprovalCard(added)) { timelineItems.Add(added); return; }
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

        var previousPrepending = timelineItems.IsPrependingHistory;
        timelineItems.IsPrependingHistory = IsPrependingHistory;
        try
        {
            SyncApprovalProjection(topLevel);
        }
        finally
        {
            timelineItems.IsPrependingHistory = previousPrepending;
        }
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

    public (ChatItemViewModel Outer, ChatItemViewModel Target)? ResolveTimelineLocation(Guid messageId, bool expandApproval = true)
    {
        foreach (var row in timelineItems)
        {
            if (row is ApprovalRunViewModel run)
            {
                var card = run.Cards.FirstOrDefault(card => card.MessageId == messageId);
                if (card is null) continue;
                if (expandApproval) run.Expand();
                return (run, card);
            }
            if (row switch
            {
                MessageItemViewModel message => message.MessageId == messageId,
                InteractionCardViewModel card => card.MessageId == messageId,
                DecisionCardViewModel card => card.MessageId == messageId,
                _ => false
            }) return (row, row);
        }
        return null;
    }
}
