using System.Text.Json;
using System.Windows.Threading;
using HarnessHub.Client.Data;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Contracts.Queries;

internal static partial class Program
{
    private static async Task CheckRemoteRefreshAsync()
    {
        using (var fixture = new Fixture())
        {
            var group = fixture.Groups[0];
            var data = fixture.Data[0];
            using var connection = new ProjectConnection(fixture.Gateway, group, Dispatcher.CurrentDispatcher, _ => { });
            await connection.StartAsync();
            var pending = new MessageItemViewModel(null, "", DateTimeOffset.UtcNow, SendState.Failed) { SendError = "SYNTHETIC_LOST_ACK" };
            group.AppendTimeline(pending, pending.CreatedAt);
            var id = Guid.NewGuid();
            var stored = data.Messages[0] with { MessageId = id, ThreadId = id, AuthorAgentId = null,
                ClientMessageId = pending.ClientMessageId.ToString("N"), Body = "" };
            await (Task)Invoke(connection, "BuildTimelineAsync", new object?[] { new[] { data.Task }, new PageResult<MessageView> { Items = [stored], NextCursor = null }, true, null })!;
            Assert(pending.MessageId == id && pending.SendState == SendState.Received && pending.SendError is null &&
                group.Items.OfType<MessageItemViewModel>().Count(message => message.MessageId == id) == 1 && !group.Items.Contains(pending),
                "timeline rebuild kept an already-confirmed local send as a failed duplicate");
        }
        // Hold each request independently, rather than relying on timing to make the service slow.
        using (var fixture = new Fixture())
        {
            var data = fixture.Data[0];
            using var connection = new ProjectConnection(fixture.Gateway, fixture.Groups[0], Dispatcher.CurrentDispatcher, _ => { });
            await connection.StartAsync();
            var initialReads = data.SnapshotReads;
            var firstGate = HoldSnapshot(data);
            var first = connection.RefreshAsync();
            await Until(() => data.SnapshotReads == initialReads + 1);
            var secondGate = HoldSnapshot(data);
            var pageGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            data.BlockMessages = pageGate;
            var pending = Enumerable.Range(0, 80).Select(i => i % 2 == 0 ? connection.RefreshAsync() : connection.ResyncAsync()).ToArray();
            await Task.Delay(25);
            Assert(data.SnapshotReads == initialReads + 1, "queued snapshot refreshes overlapped the active read");
            firstGate.SetResult();
            await first;
            await Until(() => data.SnapshotReads == initialReads + 2);
            Assert(pending.All(task => !task.IsCompleted), "queued refresh waiters completed before their batch ran");

            var thirdGate = HoldSnapshot(data);
            var later = Enumerable.Range(0, 80).Select(_ => connection.RefreshAsync()).ToArray();
            secondGate.SetResult();
            await Until(() => data.BlockedMessageReads > 0);
            Assert(pending.All(task => !task.IsCompleted), "runtime merging dropped the pending messages intent or its await semantics");
            pageGate.SetResult();
            await Task.WhenAll(pending);
            await Until(() => data.SnapshotReads == initialReads + 3);
            Assert(later.All(task => !task.IsCompleted), "later refresh batch completed before its slow snapshot");
            thirdGate.SetResult();
            await Task.WhenAll(later);
            await Task.Delay(25);
            Assert(data.SnapshotReads == initialReads + 3, "a burst became an unbounded queue of snapshot reads");
        }

        foreach (var close in new[] { false, true })
        {
            using var fixture = new Fixture();
            var group = fixture.Groups[0];
            var data = fixture.Data[0];
            using var connection = new ProjectConnection(fixture.Gateway, group, Dispatcher.CurrentDispatcher, _ => { });
            await connection.StartAsync();
            var shownName = group.Members.Single().Name;
            var initialReads = data.SnapshotReads;
            var gate = HoldSnapshot(data);
            var running = connection.RefreshAsync();
            await Until(() => data.SnapshotReads == initialReads + 1);
            var queued = Enumerable.Range(0, 40).Select(_ => connection.ResyncAsync()).ToArray();
            if (close) connection.Dispose();
            else await connection.SuspendAsync();
            await Task.WhenAll(queued);
            data.MemberName = "SYNTHETIC_RETIRED_RESULT";
            gate.SetResult();
            await running;
            Assert(group.Members.Single().Name == shownName && data.SnapshotReads == initialReads + 1,
                "parked/closed generation applied a late snapshot or ran queued work");
        }

        // Going to the background and returning while a read is in flight must fence its old result too.
        using (var fixture = new Fixture())
        {
            var group = fixture.Groups[0];
            var data = fixture.Data[0];
            using var connection = new ProjectConnection(fixture.Gateway, group, Dispatcher.CurrentDispatcher, _ => { });
            await connection.StartAsync();
            var shownName = group.Members.Single().Name;
            var initialReads = data.SnapshotReads;
            var oldGate = HoldSnapshot(data);
            var old = connection.RefreshAsync();
            await Until(() => data.SnapshotReads == initialReads + 1);
            connection.SetBackground(true);
            var freshGate = HoldSnapshot(data);
            connection.SetBackground(false);
            data.MemberName = "SYNTHETIC_OLD_RESULT";
            oldGate.SetResult();
            await old;
            await Until(() => data.SnapshotReads == initialReads + 2);
            Assert(group.Members.Single().Name == shownName, "a background round trip applied the old generation's snapshot");
            data.MemberName = "SYNTHETIC_FRESH_RESULT";
            freshGate.SetResult();
            await Until(() => group.Members.Single().Name == data.MemberName);
        }

        await CheckMessageRecoveryAsync();
        await CheckReceiverStatusRefreshAsync();
        await CheckIndependentThreadsAsync();
        Console.WriteLine("PASS: slow project reads merge runtime/messages intents, settle each batch, and fence parked/closed/background results");
    }

    private static async Task CheckMessageRecoveryAsync()
    {
        using var fixture = new Fixture();
        var group = fixture.Groups[0];
        var data = fixture.Data[0];
        UiError? error = null;
        using var connection = new ProjectConnection(fixture.Gateway, group, Dispatcher.CurrentDispatcher, status => error = status);
        await connection.StartAsync();
        var root = group.Items.OfType<MessageItemViewModel>().Last();
        var rootId = root.MessageId!.Value;
        var rootMessage = data.Messages.Single(message => message.MessageId == rootId);
        var firstPage = new TaskCompletionSource<PageResult<MessageView>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var friendReply = rootMessage with { MessageId = Guid.NewGuid(), ThreadId = rootId, ParentMessageId = rootId,
            AuthorAgentId = data.Member.AgentId, CreatedAt = rootMessage.CreatedAt.AddSeconds(1) };
        var threadReads = 0;
        fixture.QueryOverride = (method, args) => method == "GetMessagesAsync" && args?[2] is Guid threadId && threadId == rootId
            ? ++threadReads == 1 ? firstPage.Task : Task.FromResult(new PageResult<MessageView> { Items = [rootMessage, friendReply], NextCursor = null })
            : null;

        var opening = group.ThreadOpener!(root);
        await Until(() => threadReads == 1);
        var thread = group.Thread!;
        var own = new MessageItemViewModel(null, "fixed local reply", DateTimeOffset.UtcNow, SendState.Pending) { ParentMessageId = rootId };
        thread.Append(own);
        own.MessageId = Guid.NewGuid();
        own.SendState = SendState.Received;
        fixture.AddEvent(0, "message.created", friendReply.MessageId, JsonSerializer.SerializeToElement(
            new { thread_id = rootId, message_id = friendReply.MessageId, author_agent_id = data.Member.AgentId }));
        await Until(() => connection.LastEventSeq == data.Events.Count);
        firstPage.SetResult(new PageResult<MessageView> { Items = [rootMessage], NextCursor = null });
        await opening;
        await Until(() => thread.IsShown(friendReply.MessageId));
        Assert(thread.Replies.Contains(own), "a stale first thread page removed an acknowledged local reply");

        var recovered = rootMessage with { MessageId = Guid.NewGuid(), CreatedAt = DateTimeOffset.UtcNow };
        recovered = recovered with { ThreadId = recovered.MessageId };
        fixture.QueryOverride = null;
        data.FailMessages = true;
        lock (data.Sync) data.Messages.Add(recovered);
        fixture.AddEvent(0, "message.created", recovered.MessageId);
        await Until(() => error is not null);
        data.FailMessages = false;
        await Until(() => group.Items.OfType<MessageItemViewModel>().Any(item => item.MessageId == recovered.MessageId));

        var missed = recovered with { MessageId = Guid.NewGuid(), CreatedAt = DateTimeOffset.UtcNow };
        missed = missed with { ThreadId = missed.MessageId };
        lock (data.Sync)
        {
            data.Messages.Add(missed);
            data.FailEventRead = true;
        }
        await Until(() => error is not null);
        await Until(() => group.Items.OfType<MessageItemViewModel>().Any(item => item.MessageId == missed.MessageId));
        Assert(error is null, "quiet stream recovery did not clear the connection notice");
        Console.WriteLine("PASS: acknowledged replies survive old pages and failed/quiet streams catch up without new events");
    }

    private static async Task CheckReceiverStatusRefreshAsync()
    {
        using var fixture = new Fixture();
        var group = fixture.Groups[0];
        var data = fixture.Data[0];
        using var connection = new ProjectConnection(fixture.Gateway, group, Dispatcher.CurrentDispatcher, _ => { });
        await connection.StartAsync();
        var timer = (DispatcherTimer)Field(connection, "runtimeTimer")!;
        timer.Interval = TimeSpan.FromSeconds(30);
        data.MemberName = "fixed fresh receiver";
        fixture.AddEvent(0, "receiver.reported", data.Member.AgentId);
        await Until(() => group.Members.Single().Name == data.MemberName);
        Assert(timer.IsEnabled, "first receiver report did not start the throttle for trailing events");
        Console.WriteLine("PASS: the first receiver state change refreshes before the throttle interval");
    }

    private static async Task CheckIndependentThreadsAsync()
    {
        using var fixture = new Fixture();
        var group = fixture.Groups[0];
        var data = fixture.Data[0];
        fixture.AddMessage(0);
        fixture.AddMessage(0);
        using var connection = new ProjectConnection(fixture.Gateway, group, Dispatcher.CurrentDispatcher, _ => { });
        await connection.StartAsync();
        var roots = group.Items.OfType<MessageItemViewModel>().TakeLast(2).ToArray();
        var pages = roots.ToDictionary(root => root.MessageId!.Value, root =>
        {
            var stored = data.Messages.Single(message => message.MessageId == root.MessageId);
            return new List<MessageView>
            {
                stored with { MessageId = Guid.NewGuid(), ParentMessageId = stored.MessageId },
                stored with { MessageId = Guid.NewGuid(), ParentMessageId = stored.MessageId, CreatedAt = stored.CreatedAt.AddSeconds(1) }
            };
        });
        var olderReads = new List<(Guid Root, string Cursor)>();
        fixture.QueryOverride = (method, args) =>
        {
            if (method != "GetMessagesAsync" || args?[2] is not Guid id || !pages.TryGetValue(id, out var replies)) return null;
            if (args[1] is string cursor)
            {
                olderReads.Add((id, cursor));
                return Task.FromResult(new PageResult<MessageView> { Items = [replies[0]], NextCursor = null });
            }
            return Task.FromResult(new PageResult<MessageView> { Items = replies.Skip(1).ToArray(), NextCursor = id.ToString("N") });
        };

        var first = roots[0];
        var second = roots[1];
        group.ToggleThreadCommand.Execute(first);
        await Until(() => first.InlineThread is { IsLoading: false });
        group.ToggleThreadCommand.Execute(second);
        await Until(() => second.InlineThread is { IsLoading: false });
        Assert(first.IsThreadExpanded && second.IsThreadExpanded, "opening a second thread folded the first one");
        var firstThread = first.InlineThread!;
        var secondThread = second.InlineThread!;
        firstThread.Replies.OfType<HistoryEdgeViewModel>().Single().LoadCommand.Execute(null);
        secondThread.Replies.OfType<HistoryEdgeViewModel>().Single().LoadCommand.Execute(null);
        await Until(() => olderReads.Count == 2);
        Assert(olderReads.All(read => read.Cursor == read.Root.ToString("N")) && olderReads[0].Root != olderReads[1].Root,
            "opening a second thread overwrote the first thread's page cursor");

        var reply = pages[firstThread.RootId][1] with { MessageId = Guid.NewGuid(), CreatedAt = DateTimeOffset.UtcNow };
        pages[firstThread.RootId].Add(reply);
        fixture.AddEvent(0, "message.created", reply.MessageId, JsonSerializer.SerializeToElement(
            new { thread_id = firstThread.RootId, message_id = reply.MessageId, author_agent_id = data.Member.AgentId }));
        await Until(() => firstThread.IsShown(reply.MessageId));
        Assert(!secondThread.IsShown(reply.MessageId), "a reply updated the wrong open thread");

        group.ReplyCommand.Execute(first);
        group.ToggleThreadCommand.Execute(second);
        Assert(first.IsThreadExpanded && !second.IsThreadExpanded && ReferenceEquals(group.ReplyTarget, first),
            "folding one thread changed another thread's expansion or composer target");
        group.ToggleThreadCommand.Execute(second);
        Assert(ReferenceEquals(second.InlineThread, secondThread) && second.IsThreadExpanded && first.IsThreadExpanded,
            "reopening the second thread discarded its loaded state or folded the first one");
        group.Draft = "fixed reply to the first thread";
        group.SendCommand.Execute(null);
        Assert(firstThread.Replies.OfType<MessageItemViewModel>().Any(item => item.Body == "fixed reply to the first thread")
            && secondThread.Replies.OfType<MessageItemViewModel>().All(item => item.Body != "fixed reply to the first thread"),
            "the composer sent to the most recently opened thread instead of the selected reply target");
        Console.WriteLine("PASS: inline threads expand, page, refresh, and fold independently");
    }

    private static TaskCompletionSource HoldSnapshot(ProjectData data)
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        data.BlockSnapshot = gate;
        return gate;
    }
}
