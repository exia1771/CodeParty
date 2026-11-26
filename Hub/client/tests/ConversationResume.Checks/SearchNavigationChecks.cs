using System.IO;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Contracts.Queries;

internal static partial class Program
{
    private static async Task CheckSearchNavigationAsync()
    {
        // Two window requests share the same connection and load each old page once.
        using (var fixture = new Fixture())
        {
            for (var index = 0; index < 7; index++) fixture.AddMessage(0);
            var group = fixture.Groups[0];
            fixture.Shell.SelectedGroup = group;
            await Until(() => fixture.Connection?.IsLoaded == true);
            var connection = fixture.Connection!;
            var edge = group.Items.OfType<HistoryEdgeViewModel>().Single();
            var latest = group.Items.OfType<MessageItemViewModel>().Last();
            group.Draft = "fixed navigation draft";
            var reads = 0;
            fixture.QueryOverride = (method, args) =>
            {
                if (method == "GetMessagesAsync" && args![1] is not null) Interlocked.Increment(ref reads);
                return null;
            };
            var target = fixture.Data[0].Messages[0].MessageId;
            var firstRequest = connection.EnsureMessageVisibleAsync(target, CancellationToken.None);
            edge.LoadCommand.Execute(null);
            var requests = await Task.WhenAll(firstRequest, connection.EnsureMessageVisibleAsync(target, CancellationToken.None));
            Assert(reads == 4, "concurrent search navigation duplicated old page reads");
            Assert(ReferenceEquals(requests[0].Item, requests[1].Item) && group.Items.Contains(requests[0].Item), "navigation did not return the real root item");
            Assert(group.Items.Contains(latest) && ReferenceEquals(group.Items.OfType<HistoryEdgeViewModel>().Single(), edge)
                && group.Draft == "fixed navigation draft", "navigation rebuilt the conversation");

            var root = fixture.Data[0].Messages[0];
            var replies = Enumerable.Range(0, 5).Select(index => root with
            {
                MessageId = Guid.NewGuid(), ParentMessageId = root.MessageId, ThreadId = root.MessageId,
                CreatedAt = root.CreatedAt.AddMilliseconds(index + 1), Body = "fixed synthetic reply"
            }).ToArray();
            var replyReads = 0;
            fixture.QueryOverride = (method, args) =>
            {
                if (method == "GetMessageAsync" && replies.FirstOrDefault(reply => reply.MessageId == (Guid)args![1]!) is { } reply)
                    return Task.FromResult(reply);
                if (method != "GetMessagesAsync" || args![2] is not Guid) return null;
                Interlocked.Increment(ref replyReads);
                var end = args[1] is string cursor ? int.Parse(cursor, System.Globalization.CultureInfo.InvariantCulture) : replies.Length;
                var start = Math.Max(0, end - 2);
                return Task.FromResult(new PageResult<MessageView> { Items = replies.Skip(start).Take(end - start).ToArray(), NextCursor = start > 0 ? start.ToString(System.Globalization.CultureInfo.InvariantCulture) : null });
            };
            var replyTarget = await connection.EnsureMessageVisibleAsync(replies[0].MessageId, CancellationToken.None);
            Assert(replyReads == 3 && replyTarget.Thread == group.Thread && group.Thread!.Replies.Contains(replyTarget.Item), "old reply did not open and page the real thread");
            Assert(!group.Items.Contains(replyTarget.Item), "reply was spliced into the root history");
            var thread = group.Thread!;
            thread.Draft = "fixed thread draft";
            await connection.EnsureMessageVisibleAsync(replies[1].MessageId, CancellationToken.None);
            Assert(ReferenceEquals(thread, group.Thread) && thread.Draft == "fixed thread draft", "repeated reply navigation discarded the thread draft");

            fixture.Shell.IsCompact = true;
            fixture.Shell.IsFriendsSection = true;
            await fixture.Shell.NavigateToMessageAsync(root.MessageId, CancellationToken.None);
            // Threads unfold inline under their timeline root (2026-11-02): nothing floats over the conversation.
            Assert(!fixture.Shell.IsFriendsSection && ReferenceEquals(group.Thread, thread)
                && thread.Draft == "fixed thread draft", "root jump left a thread overlay obscuring the root or discarded its draft");
            Assert(group.Items.Contains(thread.Root) && thread.Root.IsThreadExpanded && ReferenceEquals(thread.Root.InlineThread, thread),
                "navigated thread did not unfold under its timeline root");
            group.ReplyCommand.Execute(thread.Root);
            Assert(ReferenceEquals(group.ReplyTarget, thread.Root) && ReferenceEquals(group.Thread, thread),
                "回复 on the root did not answer into the same retained inline thread");
            await fixture.Shell.NavigateToMessageAsync(root.MessageId, CancellationToken.None);
            await fixture.Shell.NavigateToMessageAsync(replies[1].MessageId, CancellationToken.None);
            Assert(ReferenceEquals(group.Thread, thread) && thread.Root.IsThreadExpanded,
                "reply jump did not keep the thread unfolded inline");

            group.Thread = null;
            var replyFailure = 0;
            fixture.QueryOverride = (method, args) =>
            {
                if (method == "GetMessageAsync" && replies.FirstOrDefault(reply => reply.MessageId == (Guid)args![1]!) is { } reply)
                    return Task.FromResult(reply);
                if (method != "GetMessagesAsync" || args![2] is not Guid) return null;
                if (args[1] is null)
                    return Task.FromResult(new PageResult<MessageView> { Items = replies.Skip(3).ToArray(), NextCursor = "3" });
                if (replyFailure == 0) throw new IOException("fixed synthetic old reply failure");
                return Task.FromResult(new PageResult<MessageView> { Items = [], NextCursor = replyFailure == 1 ? "3" : null });
            };
            await ExpectNavigationFailureAsync(connection.EnsureMessageVisibleAsync(replies[0].MessageId, CancellationToken.None));
            replyFailure = 1;
            await ExpectNavigationFailureAsync(connection.EnsureMessageVisibleAsync(replies[0].MessageId, CancellationToken.None));
            replyFailure = 2;
            await ExpectNavigationFailureAsync(connection.EnsureMessageVisibleAsync(replies[0].MessageId, CancellationToken.None));
        }

        using (var fixture = new Fixture())
        {
            fixture.AddApproval(0);
            fixture.Shell.SelectedGroup = fixture.Groups[0];
            await Until(() => fixture.Connection?.IsLoaded == true);
            var card = fixture.Groups[0].Items.OfType<InteractionCardViewModel>().Single();
            var result = await fixture.Connection!.EnsureMessageVisibleAsync(card.MessageId, CancellationToken.None);
            Assert(ReferenceEquals(result.Item, card) && result.Thread is null, "special-card root navigation returned a duplicate text bubble");
        }

        using (var fixture = new Fixture())
        {
            fixture.Shell.SelectedGroup = fixture.Groups[0];
            await Until(() => fixture.Connection?.IsLoaded == true);
            var target = fixture.Data[0].Messages[0].MessageId;
            fixture.Data[0].FailMessages = true;
            await ExpectNavigationFailureAsync(fixture.Connection!.EnsureMessageVisibleAsync(target, CancellationToken.None));
            fixture.Data[0].FailMessages = false;
            fixture.QueryOverride = (method, args) => method == "GetMessagesAsync" && args![1] is string cursor
                ? Task.FromResult(new PageResult<MessageView> { Items = [], NextCursor = cursor }) : null;
            await ExpectNavigationFailureAsync(fixture.Connection.EnsureMessageVisibleAsync(target, CancellationToken.None));
            fixture.QueryOverride = (method, args) => method == "GetMessagesAsync" && args![1] is not null
                ? Task.FromResult(new PageResult<MessageView> { Items = [], NextCursor = null }) : null;
            await ExpectNavigationFailureAsync(fixture.Connection.EnsureMessageVisibleAsync(target, CancellationToken.None));
        }

        // Cancellation and switching away both reject a page that ignores cancellation and arrives late.
        foreach (var switchGroup in new[] { false, true })
        using (var fixture = new Fixture())
        {
            var group = fixture.Groups[0];
            fixture.Shell.SelectedGroup = group;
            await Until(() => fixture.Connection?.IsLoaded == true);
            var connection = fixture.Connection!;
            var before = group.Items.Count;
            var blocked = new TaskCompletionSource<PageResult<MessageView>>(TaskCreationOptions.RunContinuationsAsynchronously);
            var entered = 0;
            fixture.QueryOverride = (method, args) =>
            {
                if (method != "GetMessagesAsync" || args![1] is null) return null;
                Interlocked.Increment(ref entered);
                return blocked.Task;
            };
            using var cancellation = new CancellationTokenSource();
            var navigation = connection.EnsureMessageVisibleAsync(fixture.Data[0].Messages[0].MessageId, cancellation.Token);
            await Until(() => Volatile.Read(ref entered) > 0);
            if (switchGroup) fixture.Shell.SelectedGroup = fixture.Groups[1];
            else cancellation.Cancel();
            blocked.SetResult(new PageResult<MessageView> { Items = [fixture.Data[0].Messages[0]], NextCursor = null });
            try { await navigation; throw new InvalidOperationException("late navigation silently succeeded"); }
            catch (OperationCanceledException) { }
            Assert(group.Items.Count == before, "late history page changed the previous conversation");
        }
    }

    private static async Task ExpectNavigationFailureAsync(Task task)
    {
        try { await task; }
        catch (Exception exception) when (exception is IOException or InvalidOperationException) { return; }
        throw new InvalidOperationException("missing target or failed page was reported as a successful navigation");
    }
}
