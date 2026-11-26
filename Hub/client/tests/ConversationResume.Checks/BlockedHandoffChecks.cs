using HarnessHub.Client.ViewModels.Chat;

internal static partial class Program
{
    private static async Task CheckBlockedHandoffAsync()
    {
        using var fixture = new Fixture();
        var group = fixture.Groups[0];
        fixture.Shell.SelectedGroup = group;
        await Until(() => fixture.Connection?.IsLoaded == true);
        var connection = fixture.Connection!;
        var cursor = connection.SeenCursor;
        var readThrough = group.ReadThroughSeq;
        var count = group.Items.Count;
        fixture.Data[0].BlockMessages = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.AddMessage(0);
        await Until(() => fixture.Data[0].BlockedMessageReads > 0);
        fixture.AddEvent(0, "review.created", fixture.Data[0].Task.TaskId);
        await Task.Delay(200);
        Assert(connection.SeenCursor == cursor, "consuming an event advanced past an unapplied message");
        Assert(group.ReadThroughSeq == readThrough, "receiving a message event marked its blocked body query as read");
        fixture.Shell.SelectedGroup = fixture.Groups[1];
        fixture.Data[0].BlockMessages!.TrySetResult();
        await Until(() => group.UnreadCount == 1);
        Assert(group.Items.Count == count, "blocked departed query applied the unread message");
        fixture.Shell.SelectedGroup = group;
        await Until(() => group.Items.OfType<MessageItemViewModel>().Count() == 3);
        fixture.Shell.SelectedGroup = fixture.Groups[1];
        await Task.Delay(300);
        Assert(group.UnreadCount == 0, "replaying the handoff counted a message already displayed on return");
    }
}
