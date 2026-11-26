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
        CheckFoldAndDelivery(success: false);
        CheckFoldAndDelivery(success: true);
        CheckEmptyAndError();
        CheckApprovalRowKeyboard();
        ConversationBranchChecks.CheckPhase2BranchLoads();
        Console.WriteLine("PASS: branch chunk cancellation and reload recovery; reply folding retains composer and delivery scope; empty/error/failed reply visibility");
    }

    private static void CheckFoldAndDelivery(bool success)
    {
        var channel = new Channel();
        var group = new GroupViewModel("合成回复会话", "固定测试", [Colors.Teal, Colors.CadetBlue], [], channel);
        var root = new MessageItemViewModel(null, "SYNTHETIC_ROOT", DateTimeOffset.UtcNow) { MessageId = Guid.NewGuid() };
        group.Append(root);
        var thread = new ThreadViewModel(root, group.Name, channel, _ => []) { IsLoading = false };
        group.Thread = thread;
        group.ThreadOpener = _ => Task.CompletedTask;
        thread.Append(new MessageItemViewModel(null, "SYNTHETIC_EXISTING_REPLY", DateTimeOffset.UtcNow)
            { MessageId = Guid.NewGuid(), ParentMessageId = root.MessageId });
        group.ReplyTarget = root;
        group.ToggleThreadCommand.Execute(root);
        Assert(ReferenceEquals(group.Thread, thread) && ReferenceEquals(group.ReplyTarget, root) && root.IsThreadFolded,
            "folding a thread closed its delivery scope or discarded the composer target");
        group.Draft = "SYNTHETIC_NEW_REPLY";
        group.SendCommand.Execute(null);
        var sent = channel.Sent ?? throw new InvalidOperationException("folded reply was not sent");
        Assert(sent.ParentMessageId == root.MessageId && thread.Replies.Contains(sent) && !group.Items.Contains(sent),
            "folded reply was sent into the main timeline");
        Guid? navigated = null;
        group.StoredReplySent += id => navigated = id;
        var stored = Guid.NewGuid();
        channel.Complete(success ? new SendOutcome(SendState.Received, stored) : new SendOutcome(SendState.Failed, Error: "SYNTHETIC_FAILURE"));
        Wait(() => success ? navigated is not null : sent.IsFailed);
        if (success) Assert(!root.IsThreadFolded && navigated == stored, "confirmed folded reply did not expand and navigate to its stored identity");
        else Assert(root.IsThreadFolded && root.ShowsThreadToggle && root.ThreadToggleText.Contains("发送失败") && group.Draft.Length == 0,
            "folded failure was hidden without a discoverable expand action or restored prematurely");
    }

    private static void CheckEmptyAndError()
    {
        var root = new MessageItemViewModel(null, "SYNTHETIC_ROOT", DateTimeOffset.UtcNow) { MessageId = Guid.NewGuid() };
        var thread = new ThreadViewModel(root, "固定测试", new Channel(), _ => []) { IsLoading = false };
        root.InlineThread = thread;
        thread.Reset(new HistoryEdgeViewModel(() => Task.CompletedTask), []);
        Assert(!root.ShowsThreadArea && !root.ShowsThreadToggle, "an empty history edge showed a collapse action");
        thread.Error = "SYNTHETIC_READ_ERROR";
        Assert(root.ShowsThreadArea && !root.ShowsThreadToggle, "zero-reply read error was hidden or showed a collapse action");
        thread.Error = null;
        thread.IsLoading = true;
        Assert(root.ShowsThreadArea && !root.ShowsThreadToggle, "zero-reply loading state was hidden or showed a collapse action");
    }

    private static void CheckApprovalRowKeyboard()
    {
        var run = new ApprovalRunViewModel();
        var card = new InteractionCardViewModel(Guid.NewGuid(), Guid.NewGuid(), null, "SYNTHETIC_APPROVAL", DateTimeOffset.UtcNow, (_, _) => Task.CompletedTask);
        run.Cards.Add(card);
        var list = new ListBox();
        list.Items.Add(new SystemEventViewModel("", "SYNTHETIC_PREVIOUS_ROW", DateTimeOffset.UtcNow));
        list.Items.Add(run);
        var index = (int)typeof(ChatNavigator).GetMethod("IndexOfRoot", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [list, card.MessageId])!;
        Assert(index == 1 && !run.IsCardExpanded, "passive reply-cue mapping failed to locate the card's outer row or expanded its approval run");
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
        private readonly TaskCompletionSource<SendOutcome> result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public MessageItemViewModel? Sent { get; private set; }
        public Task<SendOutcome> SendAsync(MessageItemViewModel message) { Sent = message; return result.Task; }
        public void Complete(SendOutcome outcome) => result.SetResult(outcome);
    }
}
