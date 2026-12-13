using System.Windows.Media;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Contracts.Receivers;

/// <summary>
/// Silent rounds retain their position in time independently of trigger attribution.
/// </summary>
internal static class ChatTailActivityOrderChecks
{
    public static void Run()
    {
        CheckRosterIndependentTailOrder();
        CheckConfirmedAnchorStaysAboveTail();
        CheckLateAttributionKeepsPosition();
        CheckSilentCompletion(attributionFirst: true);
        CheckSilentCompletion(attributionFirst: false);
        CheckCompletedRoundDoesNotResurface();
        CheckBroadcastSameActionKeepsOnlyAffectedMember();
        Console.WriteLine("PASS: chronological silent rounds, late attribution, completion, snapshots and broadcast isolation");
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

    private static void CheckLateAttributionKeepsPosition()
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
        Assert(items.IndexOf(aBubble) < items.IndexOf(bBubble) && Bubbles(group) == "A > B",
            "B jumped above the earlier activity after late attribution");
    }

    private static void CheckSilentCompletion(bool attributionFirst)
    {
        var friend = Friend("Silent");
        var group = Group([friend]);
        var now = DateTimeOffset.UtcNow.AddMinutes(-1);
        MessageItemViewModel Root(int seconds) => new(null, "Synthetic root", now.AddSeconds(seconds)) { MessageId = Guid.NewGuid() };
        var trigger = Root(0);
        var before = Root(10);
        var after = Root(30);
        group.Append(trigger);
        group.Append(before);
        SetTurn(friend, now.AddSeconds(20), "silent");
        var rows = group.ChatItems;
        var bubble = BubblesOf(group).Single();
        group.Append(after);
        void InPlace() => Assert(rows.IndexOf(bubble) == rows.IndexOf(before) + 1
            && rows.IndexOf(after) == rows.IndexOf(bubble) + 1, "silent activity moved away from its start time");
        InPlace();
        void Attribute()
        {
            group.DefaultTurnAnchorResolver.SetTurnAttribution(null, friend.MembershipId!.Value, friend.AgentId!.Value,
                "silent", trigger.MessageId, trigger.MessageId);
            group.RefreshChatStream();
            InPlace();
        }
        if (attributionFirst) Attribute();
        var ended = now.AddSeconds(40);
        friend.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
        {
            Status = ReceiverStatuses.Live, Session = ReceiverSessionStates.Ready, Activity = ReceiverActivities.Idle,
            LastOutcome = new ReceiverOutcome { ActionId = "silent", EventId = Guid.NewGuid(), At = ended, Outcome = ReceiverOutcomes.NoPublicReply },
            ReportedAt = ended, ExpiresAt = ended.AddMinutes(5)
        }, true, ended));
        group.Thinking.Update(group.Members);
        group.RefreshChatStream();
        InPlace();
        Assert(bubble.IsHistoricalSnapshot && (attributionFirst || bubble.AnchorRootMessageId is null),
            "completion lost the silent round or guessed a trigger");
        if (!attributionFirst) Attribute();
        Assert(bubble.AnchorRootMessageId == trigger.MessageId, "silent completion lost attribution");
        group.ChatStream.ResetForHistoryClear();
        Assert(rows.IndexOf(BubblesOf(group).Single()) == rows.IndexOf(after) + 1,
            "outcome-only history was placed by its trigger instead of its reported time");
    }

    private static void CheckCompletedRoundDoesNotResurface()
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

        var pendingNew = BubblesOf(group).Single();
        Assert(!group.ChatItems.Contains(oldBubble) && pendingNew.ActionId == newAction
            && pendingNew.AnchorRootMessageId is null && group.ChatItems.IndexOf(pendingNew) > group.ChatItems.IndexOf(newRoot),
            "a completed round remained in chat or the unconfirmed turn borrowed its anchor");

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
        Assert(!BubblesOf(group).Any(bubble => bubble.ActionId == oldAction)
            && group.DefaultTurnAnchorResolver.TryGetSnapshot(Guid.Empty, a.MembershipId.Value, oldAction, out var stored)
            && stored.Plan?.StepsTotal == 2, "snapshot lost evidence or recreated a duplicate bubble");

        var newAttr = new ActivityTurnAttribution(a.MembershipId!.Value, a.AgentId!.Value, newAction,
            Guid.NewGuid(), newRootId, newRootId);
        group.DefaultTurnAnchorResolver.ApplyPage(new ActivityAttributionPage(group.ProjectId!.Value, Guid.Empty,
            [newAttr], [], [], []));
        group.RefreshChatStream();
        var anchoredNew = BubblesOf(group).Single(bubble => bubble.ActionId == newAction);
        Assert(anchoredNew.AnchorRootMessageId == newRootId,
            "new round did not attach to its exact root after attribution arrived");
        Assert(BubblesOf(group).Count == 1, "late attribution revived the old round");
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
        var bOld = shared.Single();
        var aNew = BubblesOf(group).Single(bubble => bubble.ActionId == "act:a-new");
        Assert(ReferenceEquals(bOld, initialShared[1]) && bOld.AnchorRootMessageId == rootId && !bOld.IsHistoricalSnapshot
            && aNew.AnchorRootMessageId is null && group.ChatItems.IndexOf(bOld) < group.ChatItems.IndexOf(newRoot)
            && group.ChatItems.IndexOf(newRoot) < group.ChatItems.IndexOf(aNew),
            "ending A affected B's same-action broadcast or moved an anchored bubble");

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
        Assert(afterSnapshot.Count == 1 && ReferenceEquals(afterSnapshot.Single(), bOld) && !bOld.IsHistoricalSnapshot,
            "A's snapshot revived a duplicate or froze B's still-active broadcast round");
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
