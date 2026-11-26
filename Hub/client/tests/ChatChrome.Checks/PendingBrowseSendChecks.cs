using System.Diagnostics;
using System.IO;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;

internal static class PendingBrowseSendChecks
{
    public static void Run()
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        var folder = Path.Combine(Path.GetTempPath(), "hh-pending-browse-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var attachment = Path.Combine(folder, "synthetic.txt");
        File.WriteAllText(attachment, "SYNTHETIC_ATTACHMENT");
        try
        {
            CheckLimits();
            CheckThirteenthRefused(attachment);
            CheckLimitReconnect(attachment);
            CheckDetachedFailure(attachment, reply: false);
            CheckDetachedFailure(attachment, reply: true);
            CheckFailedThread(attachment);
            CheckLateSuccess(reply: false);
            CheckLateSuccess(reply: true);
            CheckOverflowRecovery(attachment);
        }
        finally { File.Delete(attachment); Directory.Delete(folder); }
        Console.WriteLine("PASS: pending sends survive timeline/thread navigation; late success preserves reloaded copies; recovery never resends and preserves overflow attachments");
    }

    private static void CheckLimits()
    {
        var composer = new ComposerAttachmentsViewModel();
        Assert(composer.MaxCount == 4 && composer.DropLimitText.Contains("最多 4 个", StringComparison.Ordinal),
            "an unconfigured composer must keep the legacy four-item limit");
        composer.ApplyLimit(12);
        Assert(composer.MaxCount == 12 && composer.DropLimitText.Contains("最多 12 个", StringComparison.Ordinal),
            "a twelve-item handshake must raise both the limit and its hint");
        composer.ApplyLimit(99);
        Assert(composer.MaxCount == 12, "the desktop ceiling must clamp a newer service's larger limit");
        composer.ApplyLimit(0);
        Assert(composer.MaxCount == 4, "a service without the handshake field must fall back to the legacy four");
    }

    private static void CheckThirteenthRefused(string attachment)
    {
        var (group, _) = Setup(reply: false);
        Attach(group, attachment, 12);
        group.Composer.AddFiles([attachment]);
        Assert(group.Composer.Items.Count == 12 && group.Composer.Notice?.Contains("最多 12 个", StringComparison.Ordinal) == true,
            "the thirteenth attachment must be refused with the effective limit");
    }

    private static void CheckLimitReconnect(string attachment)
    {
        var (group, _) = Setup(reply: false);
        var draft = group.Draft;
        Attach(group, attachment, 8);
        Assert(group.Composer.IsSendable && group.Composer.Notice is null, "eight attachments must be sendable at the twelve-item limit");

        group.Composer.ApplyLimit(4);
        Assert(group.Composer.Items.Count == 8 && !group.Composer.IsSendable && !group.SendCommand.CanExecute(null),
            "lowering the limit to four must keep every chip but block sending");
        Assert(group.Composer.Notice?.Contains("已保留全部附件", StringComparison.Ordinal) == true,
            "lowering the limit must explain why the retained attachments cannot be sent");
        Assert(group.Draft == draft, "lowering the limit must not touch the draft");

        group.Composer.ApplyLimit(12);
        Assert(group.Composer.Items.Count == 8 && group.Composer.IsSendable && group.SendCommand.CanExecute(null),
            "raising the limit back must make the same eight chips sendable");
        Assert(group.Composer.Notice is null, "the stale retained-attachments notice must be cleared when the limit recovers");
        Assert(group.Draft == draft, "raising the limit must not touch the draft");
    }

    private static (GroupViewModel Group, HeldChannel Channel) Setup(bool reply)
    {
        var channel = new HeldChannel();
        var group = new GroupViewModel("合成会话", "固定测试", [Colors.CadetBlue, Colors.SteelBlue], [], channel);
        group.Composer.ApplyLimit(12);
        Assert(group.Composer.MaxCount == 12 && group.Composer.DropLimitText.Contains("最多 12 个", StringComparison.Ordinal),
            "the composer did not take the service's 12-item limit");
        if (reply)
        {
            var root = new MessageItemViewModel(null, "SYNTHETIC_ROOT", DateTimeOffset.Now, SendState.Received)
                { MessageId = Guid.NewGuid() };
            group.AppendTimeline(root, root.CreatedAt);
            group.Thread = new ThreadViewModel(root, group.Name, channel, _ => []) { IsLoading = false };
            group.ReplyTarget = root;
        }
        group.Draft = "SYNTHETIC_PENDING_TEXT";
        return (group, channel);
    }

    private static void Attach(GroupViewModel group, string path, int count = 1)
    {
        group.Composer.AddFiles(Enumerable.Repeat(path, count));
        Wait(() => !group.Composer.IsReading);
        Assert(!group.Composer.HasFailures, "synthetic attachment could not be staged");
    }

    // This is the timeline/thread replacement performed by branch navigation.
    // In-flight command completion is held until the old view has been detached.
    private static void Navigate(GroupViewModel group)
    {
        group.Thread = null;
        group.ResetTimeline();
    }

    private static void CheckDetachedFailure(string attachment, bool reply)
    {
        var (group, channel) = Setup(reply);
        Attach(group, attachment);
        group.SendCommand.Execute(null);
        var sent = channel.Messages.Single();
        var clientId = sent.ClientMessageId;
        Assert(sent.Outgoing.Count == 1 && (sent.ParentMessageId is not null) == reply, "send fixture did not carry its original scope and attachment");
        Navigate(group);
        group.Draft = "SYNTHETIC_NEW_DRAFT";
        Assert(!group.Composer.HasItems && !group.Draft.Contains(sent.Body, StringComparison.Ordinal), "pending send was restored before its outcome");
        channel.Complete(new SendOutcome(SendState.Failed, Error: "SYNTHETIC_NETWORK_FAILURE"));
        Wait(() => group.Draft.Contains(sent.Body, StringComparison.Ordinal) && group.Composer.HasReady);
        Assert(group.Draft.Contains("SYNTHETIC_NEW_DRAFT", StringComparison.Ordinal), "recovery overwrote a newer draft");
        Assert(group.Composer.Items.Count == 1 && group.BranchNotice?.Contains("发送未确认", StringComparison.Ordinal) == true,
            "detached failure lost its attachment or falsely claimed definite non-delivery");
        Assert(channel.Messages.Count == 1 && sent.ClientMessageId == clientId, "navigation retried or changed the original idempotency identity");
    }

    private static void CheckFailedThread(string attachment)
    {
        var (group, channel) = Setup(reply: true);
        Attach(group, attachment);
        group.SendCommand.Execute(null);
        var sent = channel.Messages.Single();
        channel.Complete(new SendOutcome(SendState.Failed, Error: "SYNTHETIC_NETWORK_FAILURE"));
        Wait(() => sent.IsFailed);
        Assert(group.Draft.Length == 0, "visible failed reply was prematurely restored");
        Navigate(group);
        Wait(() => group.Composer.HasReady);
        Assert(group.Draft == sent.Body && group.Composer.Items.Count == 1, "failed reply was lost when its thread closed");
        group.Thread = null;
        Assert(group.Draft == sent.Body && channel.Messages.Count == 1, "thread recovery duplicated or resent the message");
    }

    private static void CheckLateSuccess(bool reply)
    {
        var (group, channel) = Setup(reply);
        group.SendCommand.Execute(null);
        var sent = channel.Messages.Single();
        var oldThread = group.Thread;
        Navigate(group);
        var id = Guid.NewGuid();
        var stored = new MessageItemViewModel(null, sent.Body, DateTimeOffset.Now, SendState.Received) { MessageId = id };
        if (reply)
        {
            var reopened = new ThreadViewModel(oldThread!.Root, group.Name, channel, _ => []) { IsLoading = false };
            reopened.Replies.Add(stored);
            group.Thread = reopened;
        }
        else group.AppendTimeline(stored, stored.CreatedAt);
        channel.Complete(new SendOutcome(SendState.Received, id));
        Wait(() => sent.IsStored);
        Assert(reply ? group.Thread!.Replies.Contains(stored) : group.Items.Contains(stored), "late success deleted the reloaded authoritative copy");
        Assert(group.Draft.Length == 0 && !group.Composer.HasItems && channel.Messages.Count == 1, "successful pending send was incorrectly restored or resent");
    }

    private static void CheckOverflowRecovery(string attachment)
    {
        var (group, channel) = Setup(reply: false);
        Attach(group, attachment);
        group.SendCommand.Execute(null);
        Navigate(group);
        Attach(group, attachment, 12);
        channel.Complete(new SendOutcome(SendState.Failed, Error: "SYNTHETIC_NETWORK_FAILURE"));
        Wait(() => group.Composer.Items.Count == 13 && !group.Composer.IsReading);
        Assert(!group.Composer.IsSendable && !group.SendCommand.CanExecute(null), "recovered overflow attachments were dropped or allowed to exceed the wire limit");
        Assert(group.Composer.Notice?.Contains("已保留全部附件", StringComparison.Ordinal) == true && channel.Messages.Count == 1,
            "overflow recovery did not explain the preserved attachments or resent them");
        group.Composer.Remove(group.Composer.Items.Last());
        Assert(group.Composer.IsSendable && group.SendCommand.CanExecute(null) && group.Composer.Notice is null,
            "removing excess attachments did not clear the warning and allow an explicit retry");
    }

    private static void Wait(Func<bool> condition)
    {
        var elapsed = Stopwatch.StartNew();
        while (!condition())
        {
            if (elapsed.Elapsed > TimeSpan.FromSeconds(5)) throw new InvalidOperationException("Synthetic pending-send check timed out");
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);
            Thread.Sleep(1);
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class HeldChannel : IMessageChannel
    {
        private readonly TaskCompletionSource<SendOutcome> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<MessageItemViewModel> Messages { get; } = [];
        public Task<SendOutcome> SendAsync(MessageItemViewModel message) { Messages.Add(message); return completion.Task; }
        public void Complete(SendOutcome result) => completion.SetResult(result);
    }
}
