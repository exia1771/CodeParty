using System.Windows.Media;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;

internal static class ComposerStateChecks
{
    public static void Run()
    {
        var group = new GroupViewModel("固定输入检查", "", [Colors.CadetBlue], [], new Channel());
        var changed = 0;
        group.SendCommand.CanExecuteChanged += (_, _) => changed++;
        group.Draft = "固定草稿";
        Assert(group.SendCommand.CanExecute(null), "nonempty draft must enable send");
        var beforeTyping = changed;
        for (var index = 0; index < 200; index++) group.Draft += "字";
        Assert(changed == beforeTyping, "typing into a sendable draft must not requery commands per key");
        group.ApplyReadOnly(true, "固定只读原因");
        Assert(changed > beforeTyping && !group.SendCommand.CanExecute(null), "read-only transition must immediately update local send command");
        group.ApplyReadOnly(false, null);
        Assert(group.SendCommand.CanExecute(null), "restoring permissions must re-enable the existing draft");
        group.Draft = "  ";
        Assert(!group.SendCommand.CanExecute(null), "whitespace draft cannot send");

        var at = DateTimeOffset.UtcNow;
        var first = new MessageItemViewModel(null, "固定第一条", at);
        var last = new MessageItemViewModel(null, "固定末尾条", at.AddMinutes(-1));
        group.Items.Add(first);
        group.Items.Add(last);
        Assert(group.LastPreview.Contains(last.Body), "timeline order, rather than timestamp, defines preview");
        var history = new MessageItemViewModel(null, "固定插入历史", at);
        group.Items.Insert(0, history);
        Assert(group.LastPreview.Contains(last.Body), "inserting history cannot replace latest preview");
        group.Items.Remove(last);
        Assert(group.LastPreview.Contains(first.Body), "removing last message must select the preceding actual message");
        group.Items.Move(0, 1);
        Assert(group.LastPreview.Contains(history.Body), "moving messages must keep preview in timeline order");
        group.Items.Clear();
        Assert(group.LastPreview == group.Topic, "clear cannot retain another conversation's cached preview");
        Console.WriteLine("PASS: local send availability follows draft and permissions without per-key requery; timeline preview survives insertion/removal/move/reset");
    }
    private static void Assert(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
    private sealed class Channel : IMessageChannel { public Task<SendOutcome> SendAsync(MessageItemViewModel message) => Task.FromResult(new SendOutcome(SendState.Received)); }
}
