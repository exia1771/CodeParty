using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.Data;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Queries;

internal static class FlatTimelineDeliveryChecks
{
    internal static void Run()
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        using var hub = new ConversationBranchChecks.BranchHub();
        var rows = hub.Messages[hub.B1];
        var root = rows[0] with { ReplyCount = 2 };
        var direct = rows[1] with { ThreadId = root.MessageId, ParentMessageId = root.MessageId, ReplyToMessageId = root.MessageId };
        var nested = rows[3] with { ThreadId = root.MessageId, ParentMessageId = root.MessageId, ReplyToMessageId = direct.MessageId };
        var unrelated = rows[2];
        var quotedOffPage = direct with { MessageId = Guid.NewGuid(), Body = "An older reply from the same thread" };
        var quotingOffPage = nested with { MessageId = Guid.NewGuid(), ReplyToMessageId = quotedOffPage.MessageId };
        var wrongTopic = quotedOffPage with { MessageId = Guid.NewGuid(), ParentMessageId = unrelated.MessageId, ThreadId = unrelated.MessageId };
        var quotingWrongTopic = nested with { MessageId = Guid.NewGuid(), ReplyToMessageId = wrongTopic.MessageId };
        var quotingDeleted = nested with { MessageId = Guid.NewGuid(), ReplyToMessageId = Guid.NewGuid() };
        var wrongBranch = quotedOffPage with { MessageId = Guid.NewGuid(), BranchId = hub.B2 };
        var quotingWrongBranch = nested with { MessageId = Guid.NewGuid(), ReplyToMessageId = wrongBranch.MessageId };
        var previewPages = false;
        rows.Clear();
        rows.AddRange([root, direct, unrelated, nested]);
        var batches = 0;
        var threadReads = 0;
        var timelineReads = 0;
        var queries = SearchChecksProxy.Make<IQueryService>((method, args) =>
        {
            if (method.Name == nameof(IQueryService.GetTimelineMessagesAsync))
            {
                Interlocked.Increment(ref timelineReads);
                var branch = (Guid?)args![1] ?? hub.Active;
                var source = hub.Messages[branch];
                var end = args[2] is string cursor ? source.FindIndex(m => m.MessageId.ToString("N") == cursor) : source.Count;
                var page = source.Take(end).TakeLast(2).ToArray();
                return Task.FromResult(new PageResult<MessageView>
                {
                    Items = page, NextCursor = end > 2 ? page[0].MessageId.ToString("N") : null, EventCursor = 0
                });
            }
            if (method.Name == nameof(IQueryService.GetMessagesByIdsAsync))
            {
                Interlocked.Increment(ref batches);
                var ids = (IReadOnlyList<Guid>)args![1]!;
                return Task.FromResult(new PageResult<MessageView>
                {
                    Items = hub.Messages.Values.SelectMany(list => list).Concat([quotedOffPage, wrongTopic, wrongBranch])
                        .Where(m => ids.Contains(m.MessageId)).Reverse().ToList()
                });
            }
            if (method.Name == nameof(IQueryService.GetBranchMessagesAsync))
            {
                var source = hub.Messages[(Guid)args![1]!];
                if (args[3] is Guid thread)
                {
                    Interlocked.Increment(ref threadReads);
                    if (previewPages)
                    {
                        return Task.FromResult(args[2] is null
                            ? new PageResult<MessageView>
                            {
                                Items = [root, quotingOffPage, quotingWrongTopic, quotingDeleted, quotingWrongBranch],
                                NextCursor = "older-topic"
                            }
                            : new PageResult<MessageView> { Items = [quotedOffPage] });
                    }
                    return Task.FromResult(new PageResult<MessageView> { Items = source.Where(m => m.ThreadId == thread).ToArray() });
                }
                return Task.FromResult(new PageResult<MessageView> { Items = source.Where(m => m.ParentMessageId is null).ToArray() });
            }
            return ((SearchChecksProxy)hub.Queries).Handler(method, args);
        });

        ServiceGateway Gateway(bool flat) => new(queries, hub.Commands, hub.Admin, hub.Events,
            entries: new MetaEntriesView { Http = true, Mcp = true, A2a = false, EventStream = true, FlatMessageTimeline = flat });
        GroupViewModel Group(ServiceGateway gateway) => new("timeline", "", [Colors.SteelBlue], [],
            new ProjectMessageChannel(gateway, hub.ProjectId)) { ProjectId = hub.ProjectId };

        var gateway = Gateway(true);
        var group = Group(gateway);
        using (var connection = new ProjectConnection(gateway, group, Dispatcher.CurrentDispatcher, _ => { }))
        {
            Pump(connection.StartAsync());
            Wait(() => group.Branches?.IsListLoaded == true);
            MessageItemViewModel[] Timeline() => group.Items.OfType<MessageItemViewModel>().ToArray();
            var reply = Timeline().Single(m => m.MessageId == nested.MessageId);
            Assert(Timeline().Select(m => m.MessageId).SequenceEqual([unrelated.MessageId, nested.MessageId])
                && reply.ChatRoot?.MessageId == root.MessageId && reply.ReplyToMessageId == direct.MessageId
                && reply.ReplyToText?.Contains(direct.Body, StringComparison.Ordinal) == true && batches == 1 && threadReads == 0,
                "nested reply failed to resolve its off-page root and direct target in a single lookup");
            var navigate = connection.EnsureMessageVisibleAsync(nested.MessageId, CancellationToken.None);
            Pump(navigate);
            Assert(ReferenceEquals(navigate.Result.Item, reply) && navigate.Result.Thread is null && Timeline().Length == 2,
                "navigating to a flat reply unnecessarily opened or paged its thread");

            Pump(group.ThreadOpener!(reply.ChatRoot!));
            Assert(threadReads == 1 && group.Thread?.RootId == root.MessageId && Timeline().Length == 2,
                "off-page topic failed to open independently of the main timeline");
            group.Thread = null;
            var edge = group.Items.OfType<HistoryEdgeViewModel>().Single();
            edge.LoadCommand.Execute(null);
            Wait(() => !edge.IsLoading);
            Assert(Timeline().Select(m => m.MessageId).SequenceEqual(rows.Select(m => (Guid?)m.MessageId))
                && ReferenceEquals(reply.ChatRoot, Timeline()[0]) && Timeline()[1].ReplyToText?.Contains(root.Body) == true,
                "paging across the thread boundary lost a message, duplicated a topic row or changed its root");

            hub.EmitFriendMessage(group.Members.First().Name, hub.B1, reply: true);
            var live = rows[^1];
            Wait(() => Timeline().Any(m => m.MessageId == live.MessageId));
            Assert(Timeline()[^1].ChatRoot?.MessageId == root.MessageId, "closed-topic live reply missed its root");

            var pending = new MessageItemViewModel(null, "pending", DateTimeOffset.UtcNow, SendState.Pending)
                { ParentMessageId = root.MessageId, ReplyToMessageId = nested.MessageId };
            group.AppendTimeline(pending, pending.CreatedAt);
            var stored = direct with
            {
                MessageId = Guid.NewGuid(), ReplyToMessageId = nested.MessageId, CreatedAt = pending.CreatedAt,
                ClientMessageId = pending.ClientMessageId.ToString("N")
            };
            rows.Add(stored);
            Pump(connection.ResyncAsync());
            Assert(pending.MessageId == stored.MessageId && pending.SendState == SendState.Received
                && Timeline().Length == rows.Count && ReferenceEquals(Timeline()[^1], pending)
                && pending.ReplyToText?.Contains(nested.Body) == true && Timeline()[0].ReplyCount == 4,
                "catch-up duplicated an optimistic reply or lost the nested quote");

            Pump(group.ThreadOpener!(Timeline()[0]));
            hub.EmitFriendMessage(group.Members.First().Name, hub.B1, reply: true);
            var shared = rows[^1];
            Wait(() => group.Thread?.Replies.OfType<MessageItemViewModel>().Any(m => m.MessageId == shared.MessageId) == true);
            Assert(Timeline().Count(m => m.MessageId == shared.MessageId) == 1,
                "an open topic swallowed or duplicated live delivery in the main timeline");

            group.Thread = null;
            previewPages = true;
            var previousBatches = batches;
            var previousRows = Timeline();
            Pump(group.ThreadPreviewOpener!(previousRows[0], CancellationToken.None));
            var preview = group.Thread!;
            Assert(batches == previousBatches + 1 && !preview.IsShown(quotedOffPage.MessageId)
                && preview.FindReply(quotingOffPage.MessageId) is { CanJumpToReplyQuote: true } quoting
                && quoting.ReplyToText?.Contains(quotedOffPage.Body, StringComparison.Ordinal) == true
                && preview.FindReply(quotingWrongTopic.MessageId) is { CanJumpToReplyQuote: false }
                && preview.FindReply(quotingWrongBranch.MessageId) is { CanJumpToReplyQuote: false }
                && preview.FindReply(quotingDeleted.MessageId) is { CanJumpToReplyQuote: false },
                "preview quotes did not resolve across pages or accepted an unavailable target");
            Pump(((HistoryEdgeViewModel)preview.Replies[0]).LoadOlderAsync());
            Assert(preview.IsShown(quotedOffPage.MessageId) && Timeline().SequenceEqual(previousRows),
                "preview pagination did not reveal the exact target independently of the main timeline");
            group.Thread = null;
            previewPages = false;

            var other = hub.Messages[hub.B2];
            other[^1] = other[^1] with { ThreadId = other[0].MessageId, ParentMessageId = other[0].MessageId,
                ReplyToMessageId = other[0].MessageId };
            Pump(group.Branches!.RequestSwitchToAsync(hub.B2));
            Wait(() => !group.IsHistoryLoading && Timeline().LastOrDefault()?.ChatRoot?.MessageId == other[0].MessageId);
            Assert(Timeline().Length == 2 && Timeline()[^1].MessageId == other[^1].MessageId,
                "branch switch retained another branch's replies");
        }

        var before = timelineReads;
        var legacy = Gateway(false);
        var oldGroup = Group(legacy);
        using var oldConnection = new ProjectConnection(legacy, oldGroup, Dispatcher.CurrentDispatcher, _ => { });
        Pump(oldConnection.StartAsync());
        hub.EmitFriendMessage(oldGroup.Members.First().Name, hub.B1, reply: true);
        var legacyReply = rows[^1];
        Wait(() => oldGroup.Items.OfType<MessageItemViewModel>().Any(item => item.MessageId == legacyReply.MessageId));
        Pump(oldGroup.ThreadOpener!(oldGroup.Items.OfType<MessageItemViewModel>().First()));
        Assert(before == timelineReads && oldGroup.Thread?.Replies.OfType<MessageItemViewModel>().Any(m => m.MessageId == nested.MessageId) == true,
            "legacy history or live delivery required the flat timeline endpoint");
        Console.WriteLine("PASS: flat history, nested references, topic, paging, optimistic reply, branch switch and legacy delivery");
    }

    private static void Pump(Task task)
    {
        Wait(() => task.IsCompleted);
        task.GetAwaiter().GetResult();
    }

    private static void Wait(Func<bool> ready)
    {
        var until = DateTime.UtcNow.AddSeconds(8);
        while (!ready())
        {
            if (DateTime.UtcNow > until) throw new TimeoutException("flat timeline delivery");
            Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.Background, new Action(() => { }));
            Thread.Sleep(5);
        }
    }

    private static void Assert(bool condition, string error)
    {
        if (!condition) throw new InvalidOperationException(error);
    }
}
