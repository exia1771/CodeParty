using System.Windows.Media;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Contracts.Receivers;

/// <summary>
/// Regression checks for unanchored live activity bubbles. The tail is ordered by the actual
/// activity start time, never by the conversation roster; confirmed anchors keep their exact
/// message position. A late attribution may move only the confirmed bubble.
/// </summary>
internal static class ChatTailActivityOrderChecks
{
    public static void Run()
    {
        CheckRosterIndependentTailOrder();
        CheckConfirmedAnchorStaysAboveTail();
        CheckLateAttributionMovesOnlyItsBubble();
        CheckConfirmedRoundRetainedUntilSnapshot();
        CheckBroadcastSameActionKeepsOnlyAffectedMember();
        Console.WriteLine("PASS: tail activity order is chronological across an out-of-order roster, confirmed anchors stay put, late attribution moves only its own bubble, a confirmed old round is retained until its snapshot, and a broadcast member still on the old round keeps its live bubble");
    }

    private static void CheckRosterIndependentTailOrder()
    {
        var a = Friend("A");
        var b = Friend("B");
        // Roster is deliberately B, A. Activation is A then B.
        var group = Group([b, a]);
        var now = DateTimeOffset.UtcNow;

        SetTurn(a, now, "act:a");
        group.RefreshChatStream();
        Assert(Bubbles(group) == "A", $"only A should be live after A starts, got {Bubbles(group)}");

        SetTurn(b, now.AddSeconds(1), "act:b");
        group.RefreshChatStream();
        Assert(Bubbles(group) == "A > B",
            $"a later B must stay below the already-running A despite roster B,A; got {Bubbles(group)}");
        Assert(Bubbles(group).Split(" > ").Length == 2, "tail order lost a live bubble");
    }

    private static void CheckConfirmedAnchorStaysAboveTail()
    {
        var a = Friend("A");
        var b = Friend("B");
        var group = Group([b, a]);
        var now = DateTimeOffset.UtcNow;
        var rootId = Guid.NewGuid();
        var root = new MessageItemViewModel(null, "Synthetic root", now)
        {
            MessageId = rootId
        };
        group.Append(root);

        var aAction = "act:a";
        var aAttr = new ActivityTurnAttribution(a.MembershipId!.Value, a.AgentId!.Value, aAction,
            Guid.NewGuid(), rootId, rootId);
        group.DefaultTurnAnchorResolver.ApplyPage(new ActivityAttributionPage(group.ProjectId!.Value, Guid.Empty,
            [aAttr], [], [], []));
        SetTurn(a, now.AddSeconds(1), aAction);
        SetTurn(b, now.AddSeconds(2), "act:b");
        group.RefreshChatStream();

        var items = group.ChatItems.ToList();
        var aBubble = items.OfType<FriendActivityBubbleViewModel>().Single(bubble => bubble.AgentId == a.AgentId);
        var bBubble = items.OfType<FriendActivityBubbleViewModel>().Single(bubble => bubble.AgentId == b.AgentId);
        Assert(aBubble.AnchorRootMessageId == rootId,
            "a confirmed anchor did not stay on its exact root");
        Assert(items.IndexOf(aBubble) < items.IndexOf(bBubble),
            "the confirmed anchor moved below a later unanchored activity");
        Assert(bBubble.AnchorRootMessageId is null, "the later unanchored activity acquired an invented anchor");
    }

    private static void CheckLateAttributionMovesOnlyItsBubble()
    {
        var a = Friend("A");
        var b = Friend("B");
        var group = Group([b, a]);
        var now = DateTimeOffset.UtcNow;
        var rootId = Guid.NewGuid();
        var root = new MessageItemViewModel(null, "Synthetic root", now)
        {
            MessageId = rootId
        };
        group.Append(root);

        SetTurn(a, now.AddSeconds(1), "act:a");
        SetTurn(b, now.AddSeconds(2), "act:b");
        group.RefreshChatStream();
        Assert(Bubbles(group) == "A > B", $"initial tail order should be A > B, got {Bubbles(group)}");

        // B's attribution arrives late. A has no attribution and must keep its tail position.
        var bAttr = new ActivityTurnAttribution(b.MembershipId!.Value, b.AgentId!.Value, "act:b",
            Guid.NewGuid(), rootId, rootId);
        group.DefaultTurnAnchorResolver.ApplyPage(new ActivityAttributionPage(group.ProjectId!.Value, Guid.Empty,
            [bAttr], [], [], []));
        group.RefreshChatStream();

        var items = group.ChatItems.ToList();
        var aBubble = items.OfType<FriendActivityBubbleViewModel>().Single(bubble => bubble.AgentId == a.AgentId);
        var bBubble = items.OfType<FriendActivityBubbleViewModel>().Single(bubble => bubble.AgentId == b.AgentId);
        Assert(bBubble.AnchorRootMessageId == rootId, "B's late attribution did not resolve to its confirmed root");
        Assert(aBubble.AnchorRootMessageId is null, "A was given an anchor it never received");
        Assert(bBubble.ActionId == "act:b" && aBubble.ActionId == "act:a",
            "late attribution replaced the wrong round key");
        Assert(items.IndexOf(bBubble) < items.IndexOf(aBubble),
            "B should move to its confirmed root while A remains in the tail");
        Assert(Bubbles(group) == "B > A",
            $"only B may move after late attribution; got {Bubbles(group)}");
    }

    private static void CheckConfirmedRoundRetainedUntilSnapshot()
    {
        var a = Friend("A");
        var group = Group([a]);
        var now = DateTimeOffset.UtcNow;
        var oldRootId = Guid.NewGuid();
        var newRootId = Guid.NewGuid();
        var oldRoot = new MessageItemViewModel(null, "Synthetic old root", now) { MessageId = oldRootId };
        var newRoot = new MessageItemViewModel(null, "Synthetic new root", now.AddSeconds(3)) { MessageId = newRootId };
        group.Append(oldRoot);

        var oldAction = "act:old";
        var newAction = "act:new";
        var oldAttr = new ActivityTurnAttribution(a.MembershipId!.Value, a.AgentId!.Value, oldAction,
            Guid.NewGuid(), oldRootId, oldRootId);
        group.DefaultTurnAnchorResolver.ApplyPage(new ActivityAttributionPage(group.ProjectId!.Value, Guid.Empty,
            [oldAttr], [], [], []));
        SetTurn(a, now.AddSeconds(1), oldAction);
        group.RefreshChatStream();
        var oldBubble = BubblesOf(group).Single(bubble => bubble.ActionId == oldAction);
        Assert(oldBubble.AnchorRootMessageId == oldRootId && !oldBubble.IsHistoricalSnapshot,
            "old confirmed round did not start live at its root");

        group.Append(newRoot);
        SetTurn(a, now.AddSeconds(4), newAction);
        group.RefreshChatStream();

        var retained = BubblesOf(group).Single(bubble => bubble.ActionId == oldAction);
        var pendingNew = BubblesOf(group).Single(bubble => bubble.ActionId == newAction);
        Assert(retained.AnchorRootMessageId == oldRootId && retained.IsHistoricalSnapshot,
            "old confirmed round vanished when the new round started before its snapshot");
        Assert(pendingNew.AnchorRootMessageId is null,
            "new round was attached before its exact attribution arrived");
        var items = group.ChatItems.ToList();
        Assert(items.IndexOf(retained) < items.IndexOf(newRoot) && items.IndexOf(newRoot) < items.IndexOf(pendingNew),
            "retained old bubble or pending new bubble is not at its chronological boundary");

        group.ChatStream.ResetForHistoryClear();
        Assert(!BubblesOf(group).Any(bubble => bubble.ActionId == oldAction),
            "history clear kept the retained old bubble alive without its snapshot");

        var snapshot = new ChatActivitySnapshotView
        {
            Attribution = oldAttr,
            Sequence = 1,
            FirstStartedAt = now.AddSeconds(1),
            ObservedAt = now.AddSeconds(2),
            Plan = new ChatActivityPlanSnapshot("old-plan", null, now.AddSeconds(2), 2, 1, 1, null)
        };
        group.DefaultTurnAnchorResolver.ApplySnapshotPage(new ChatActivitySnapshotPage(
            group.ProjectId!.Value, Guid.Empty, [snapshot], false, 1));
        group.RefreshChatStream();
        retained = BubblesOf(group).Single(bubble => bubble.ActionId == oldAction);
        Assert(retained.AnchorRootMessageId == oldRootId && retained.IsHistoricalSnapshot
                && retained.HasPlanProgress && retained.PlanFractionText == "1/2" && retained.HasPlanEntriesNotRecorded,
            "old round did not update in place when its snapshot arrived");
        Assert(BubblesOf(group).Count(bubble => bubble.ActionId == oldAction) == 1,
            "old round was duplicated after its snapshot arrived");

        var newAttr = new ActivityTurnAttribution(a.MembershipId!.Value, a.AgentId!.Value, newAction,
            Guid.NewGuid(), newRootId, newRootId);
        group.DefaultTurnAnchorResolver.ApplyPage(new ActivityAttributionPage(group.ProjectId!.Value, Guid.Empty,
            [newAttr], [], [], []));
        group.RefreshChatStream();
        var anchoredNew = BubblesOf(group).Single(bubble => bubble.ActionId == newAction);
        Assert(anchoredNew.AnchorRootMessageId == newRootId,
            "new round did not attach to its exact root after attribution arrived");
        Assert(BubblesOf(group).Single(bubble => bubble.ActionId == oldAction).AnchorRootMessageId == oldRootId,
            "new attribution moved or removed the retained old round");
    }

    private static void CheckBroadcastSameActionKeepsOnlyAffectedMember()
    {
        var a = Friend("A");
        var b = Friend("B");
        var group = Group([a, b]);
        var now = DateTimeOffset.UtcNow;
        var rootId = Guid.NewGuid();
        var newRootId = Guid.NewGuid();
        var root = new MessageItemViewModel(null, "Synthetic broadcast root", now) { MessageId = rootId };
        var newRoot = new MessageItemViewModel(null, "Synthetic new root", now.AddSeconds(3)) { MessageId = newRootId };
        group.Append(root);

        const string sharedAction = "act:shared";
        var sharedEvent = Guid.NewGuid();
        var aAttr = new ActivityTurnAttribution(a.MembershipId!.Value, a.AgentId!.Value, sharedAction,
            sharedEvent, rootId, rootId);
        var bAttr = new ActivityTurnAttribution(b.MembershipId!.Value, b.AgentId!.Value, sharedAction,
            sharedEvent, rootId, rootId);
        group.DefaultTurnAnchorResolver.ApplyPage(new ActivityAttributionPage(group.ProjectId!.Value, Guid.Empty,
            [aAttr, bAttr], [], [], []));
        SetTurn(a, now.AddSeconds(1), sharedAction);
        SetTurn(b, now.AddSeconds(1), sharedAction);
        group.RefreshChatStream();

        var initialShared = BubblesOf(group).Where(bubble => bubble.ActionId == sharedAction).ToList();
        Assert(initialShared.Count == 2
                && initialShared[0].AgentId == a.AgentId && initialShared[1].AgentId == b.AgentId,
            "broadcast root did not start the original A > B anchored live order");

        group.Append(newRoot);
        SetTurn(a, now.AddSeconds(4), "act:a-new");
        group.RefreshChatStream();

        var shared = BubblesOf(group).Where(bubble => bubble.ActionId == sharedAction).ToList();
        var aOld = shared.Single(bubble => bubble.AgentId == a.AgentId);
        var bOld = shared.Single(bubble => bubble.AgentId == b.AgentId);
        var aNew = BubblesOf(group).Single(bubble => bubble.ActionId == "act:a-new");
        Assert(aOld.AnchorRootMessageId == rootId && aOld.IsHistoricalSnapshot,
            "A's old broadcast bubble was hidden by B's still-active identical action");
        Assert(bOld.AnchorRootMessageId == rootId && !bOld.IsHistoricalSnapshot,
            "B's still-active broadcast bubble was incorrectly frozen by A's new turn");
        Assert(aNew.AnchorRootMessageId is null,
            "A's new round was attached before its attribution arrived");
        var items = group.ChatItems.ToList();
        Assert(shared[0].AgentId == a.AgentId && shared[1].AgentId == b.AgentId,
            "retention appended A's old bubble and swapped the same-root A > B order");
        Assert(items.IndexOf(aOld) < items.IndexOf(newRoot) && items.IndexOf(bOld) < items.IndexOf(newRoot)
                && items.IndexOf(newRoot) < items.IndexOf(aNew),
            "broadcast retention changed the chronological boundary or moved an anchored bubble");

        var aSnapshot = new ChatActivitySnapshotView
        {
            Attribution = aAttr,
            Sequence = 1,
            FirstStartedAt = now.AddSeconds(1),
            ObservedAt = now.AddSeconds(2),
            Plan = new ChatActivityPlanSnapshot("shared-old-plan", null, now.AddSeconds(2), 2, 1, 1, null)
        };
        group.DefaultTurnAnchorResolver.ApplySnapshotPage(new ChatActivitySnapshotPage(
            group.ProjectId!.Value, Guid.Empty, [aSnapshot], false, 1));
        group.RefreshChatStream();

        var afterSnapshot = BubblesOf(group).Where(bubble => bubble.ActionId == sharedAction).ToList();
        aOld = afterSnapshot.Single(bubble => bubble.AgentId == a.AgentId);
        bOld = afterSnapshot.Single(bubble => bubble.AgentId == b.AgentId);
        Assert(afterSnapshot[0].AgentId == a.AgentId && afterSnapshot[1].AgentId == b.AgentId,
            "A's snapshot returning swapped the same-root A > B order");
        Assert(aOld.HasPlanProgress && aOld.PlanFractionText == "1/2",
            "A's old snapshot did not fill the plan in place");
        Assert(!bOld.IsHistoricalSnapshot,
            "A's snapshot incorrectly froze B's still-active broadcast round");
    }

    private static List<FriendActivityBubbleViewModel> BubblesOf(GroupViewModel group) =>
        group.ChatItems.OfType<FriendActivityBubbleViewModel>().ToList();

    private static GroupViewModel Group(IReadOnlyList<MemberViewModel> members) =>
        new("Synthetic tail order", "", [Colors.CadetBlue], members, new Channel())
        {
            ProjectId = Guid.NewGuid()
        };

    private static string Bubbles(GroupViewModel group) =>
        string.Join(" > ", group.ChatItems.OfType<FriendActivityBubbleViewModel>().Select(bubble => bubble.Member.Name));

    private static MemberViewModel Friend(string name) =>
        new(name, "synthetic", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "", [])
        {
            AgentId = Guid.NewGuid(),
            MembershipId = Guid.NewGuid()
        };

    private static void SetTurn(MemberViewModel friend, DateTimeOffset at, string? action)
    {
        friend.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
        {
            Status = ReceiverStatuses.Live,
            Session = ReceiverSessionStates.Ready,
            Activity = action is null ? ReceiverActivities.Idle : ReceiverActivities.Responding,
            ActiveTurn = action is null
                ? null
                : new ReceiverActiveTurn { ExecutionId = Guid.NewGuid(), ActionId = action, StartedAt = at },
            ReportedAt = at,
            ExpiresAt = at.AddMinutes(5)
        }, true, at));
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("ChatTailActivityOrderChecks: " + message);
    }

    private sealed class Channel : IMessageChannel
    {
        public Task<SendOutcome> SendAsync(MessageItemViewModel message) =>
            Task.FromResult(new SendOutcome(SendState.Received));
    }
}
