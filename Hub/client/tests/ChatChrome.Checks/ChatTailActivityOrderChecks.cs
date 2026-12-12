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
        Console.WriteLine("PASS: tail activity order is chronological across an out-of-order roster, confirmed anchors stay put, and late attribution moves only its own bubble");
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
