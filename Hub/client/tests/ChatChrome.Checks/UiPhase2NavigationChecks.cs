using System.Windows.Media;
using System.Windows.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Reflection;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.Views.Chat;

internal static class UiPhase2NavigationChecks
{
    public static void Run()
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        CheckFlatReplyDelivery(success: false);
        CheckFlatReplyDelivery(success: true);
        CheckEmptyAndError();
        CheckApprovalRowKeyboard();
        ConversationBranchChecks.CheckPhase2BranchLoads();
        Console.WriteLine("PASS: branch chunk cancellation and reload recovery; flat reply send retains timeline root/target, failure retry recovery and popup entry visibility");
    }

    private static void CheckFlatReplyDelivery(bool success)
    {
        var channel = new Channel();
        var group = new GroupViewModel("合成回复会话", "固定测试", [Colors.Teal, Colors.CadetBlue], [], channel) { FlatMessageTimeline = true };
        var root = new MessageItemViewModel(null, "SYNTHETIC_ROOT", DateTimeOffset.UtcNow) { MessageId = Guid.NewGuid() };
        group.Append(root);
        var target = new MessageItemViewModel(null, "SYNTHETIC_EXISTING_REPLY", root.CreatedAt.AddSeconds(1))
        {
            MessageId = Guid.NewGuid(),
            ParentMessageId = root.MessageId,
            ReplyToMessageId = root.MessageId,
            ChatRoot = root,
            ReplyToText = "回复主楼",
            SupportsReply = false
        };
        root.ReplyCount = 1;
        group.Append(target);
        var thread = new ThreadViewModel(root, group.Name, channel, _ => []) { IsLoading = false, TimelineRoot = root };
        thread.Append(target);
        var opens = 0;
        group.ThreadOpener = _ => { opens++; return Task.CompletedTask; };
        Guid? navigated = null;
        group.StoredReplySent += id => navigated = id;

        group.ReplyCommand.Execute(target);
        Assert(ReferenceEquals(group.ReplyTarget, target) && !root.IsThreadFolded,
            "reply selection lost the composer target or folded the root");
        group.Draft = "SYNTHETIC_NEW_REPLY";
        group.SendCommand.Execute(null);
        Assert(channel.Sent.Count == 1, "reply command did not send through the main composer");
        var sent = channel.Sent[0];
        Assert(ReferenceEquals(sent, group.Items.OfType<MessageItemViewModel>().Last())
            && sent.ParentMessageId == root.MessageId && sent.ReplyToMessageId == target.MessageId
            && sent.ChatRoot == root && group.ChatItems.Contains(sent)
            && !thread.Replies.Contains(sent) && opens == 0 && !root.IsThreadFolded,
            "flat reply was not appended to group.Items with root/actual target or opened/folded a thread");
        Assert(group.Draft.Length == 0 && group.ReplyTarget is null, "reply send did not clear the draft or target");
        if (success)
        {
            var stored = Guid.NewGuid();
            channel.Complete(new SendOutcome(SendState.Received, stored));
            Wait(() => sent.SendState == SendState.Received && sent.MessageId == stored);
            Assert(group.Items.OfType<MessageItemViewModel>().Count(item => ReferenceEquals(item, sent)) == 1
                && group.ChatItems.OfType<MessageItemViewModel>().Count(item => ReferenceEquals(item, sent)) == 1
                && sent.ParentMessageId == root.MessageId && sent.ReplyToMessageId == target.MessageId
                && sent.ChatRoot == root && !root.IsThreadFolded && navigated is null && opens == 0,
                "confirmed flat reply duplicated, lost its targets, folded the root or navigated the reader");
        }
        else
        {
            channel.Complete(new SendOutcome(SendState.Failed, Error: "SYNTHETIC_FAILURE"));
            Wait(() => sent.IsFailed);
            Assert(group.Items.Contains(sent) && group.ChatItems.Contains(sent)
                && sent.ParentMessageId == root.MessageId && sent.ReplyToMessageId == target.MessageId
                && sent.ChatRoot == root && !root.IsThreadFolded
                && sent.RetryCommand is not null && sent.RetryCommand.CanExecute(null)
                && navigated is null && opens == 0 && group.Draft.Length == 0,
                "failed flat reply was hidden, lost its root/target or became unrecoverable");
            sent.RetryCommand!.Execute(null);
            Wait(() => channel.Sent.Count == 2);
            Assert(ReferenceEquals(channel.Sent[1], sent), "retry did not reuse the failed flat reply");
            var recoveredId = Guid.NewGuid();
            channel.Complete(new SendOutcome(SendState.Received, recoveredId));
            Wait(() => sent.SendState == SendState.Received && sent.MessageId == recoveredId);
            Assert(!sent.IsFailed && sent.ParentMessageId == root.MessageId && sent.ReplyToMessageId == target.MessageId
                && sent.ChatRoot == root && !root.IsThreadFolded
                && group.Items.OfType<MessageItemViewModel>().Count(item => ReferenceEquals(item, sent)) == 1
                && group.ChatItems.OfType<MessageItemViewModel>().Count(item => ReferenceEquals(item, sent)) == 1
                && navigated is null && opens == 0,
                "retried flat reply duplicated or lost its root/target or navigated the reader");
        }
    }

    private static void CheckEmptyAndError()
    {
        var root = new MessageItemViewModel(null, "SYNTHETIC_ROOT", DateTimeOffset.UtcNow) { MessageId = Guid.NewGuid() };
        var thread = new ThreadViewModel(root, "固定测试", new Channel(), _ => []) { IsLoading = false };
        root.InlineThread = thread;
        thread.Reset(new HistoryEdgeViewModel(() => Task.CompletedTask), []);
        Assert(!root.ShowsThreadArea && !root.ShowsThreadToggle, "an empty history edge showed a reply popup entry or fold action");
        thread.Error = "SYNTHETIC_READ_ERROR";
        Assert(root.ShowsThreadArea && !root.ShowsThreadToggle, "zero-reply read error was hidden or showed a fold action");
        thread.Error = null;
        thread.IsLoading = true;
        Assert(root.ShowsThreadArea && !root.ShowsThreadToggle, "zero-reply loading state was hidden or showed a fold action");
    }

    private static void CheckApprovalRowKeyboard()
    {
        var run = new ApprovalRunViewModel();
        var card = new InteractionCardViewModel(Guid.NewGuid(), Guid.NewGuid(), null, "SYNTHETIC_APPROVAL", DateTimeOffset.UtcNow, (_, _) => Task.CompletedTask);
        run.Cards.Add(card);
        var group = new GroupViewModel("合成审批会话", "固定测试", [Colors.Teal, Colors.CadetBlue], [], new Channel());
        group.Append(new SystemEventViewModel("", "SYNTHETIC_PREVIOUS_ROW", DateTimeOffset.UtcNow));
        group.Append(run);
        var location = group.ResolveTimelineLocation(card.MessageId, expandApproval: false);
        Assert(location?.Outer == run && location?.Target == card && !run.IsCardExpanded,
            "passive reply-cue mapping failed to locate the card's outer row or expanded its approval run");
        var row = new Border { DataContext = run, Focusable = true };
        var view = new ChatView();
        var handler = typeof(ChatView).GetMethod("OnChatItemKeyDown", BindingFlags.Instance | BindingFlags.NonPublic)!;
        row.KeyDown += (sender, args) => handler.Invoke(view, [sender, args]);
        var window = new Window { Content = row, Width = 100, Height = 100, ShowActivated = false, ShowInTaskbar = false };
        window.Show();
        try
        {
            foreach (var key in new[] { Key.Enter, Key.Space })
            {
                var wasExpanded = run.IsCardExpanded;
                var args = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(row), Environment.TickCount, key)
                    { RoutedEvent = Keyboard.KeyDownEvent };
                row.RaiseEvent(args);
                Assert(args.Handled && run.IsCardExpanded != wasExpanded, "approval-run row did not execute its primary action from Enter/Space");
            }
        }
        finally { window.Close(); }
    }

    private static void Wait(Func<bool> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(5);
        while (!condition() && DateTime.UtcNow < until)
        {
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);
            Thread.Sleep(1);
        }
        Assert(condition(), "synthetic reply delivery timed out");
    }

    private static void Assert(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }

    private sealed class Channel : IMessageChannel
    {
        private readonly List<TaskCompletionSource<SendOutcome>> pending = [];
        public List<MessageItemViewModel> Sent { get; } = [];
        public Task<SendOutcome> SendAsync(MessageItemViewModel message)
        {
            Sent.Add(message);
            var result = new TaskCompletionSource<SendOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
            pending.Add(result);
            return result.Task;
        }
        public void Complete(SendOutcome outcome)
        {
            Assert(pending.Count > 0, "no pending reply send");
            var first = pending[0];
            pending.RemoveAt(0);
            first.SetResult(outcome);
        }
    }
}
