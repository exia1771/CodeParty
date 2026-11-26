using System.IO;
using System.Windows.Threading;
using HarnessHub.Client.Data;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Interactions;
using HarnessHub.Contracts.Queries;

internal static partial class Program
{
    private static async Task CheckInitialApprovalHistoryAsync()
    {
        await CheckInitialApprovalHistoryAsync(inlineCards: false);
        await CheckInitialApprovalHistoryAsync(inlineCards: true);
    }

    private static async Task CheckInitialApprovalHistoryAsync(bool inlineCards)
    {
        using var fixture = new Fixture();
        var group = fixture.Groups[0];
        var data = fixture.Data[0];
        var template = data.Messages[^1];
        var cards = Enumerable.Range(0, 9).Select(index => new InteractionView
        {
            InteractionId = Guid.NewGuid(), MessageId = Guid.NewGuid(), ProjectId = template.ProjectId,
            RequesterAgentId = data.Member.AgentId, RequesterConnectorId = Guid.NewGuid(), Kind = InteractionKinds.ToolApproval,
            Title = "Fixed history approval", AllowText = false, Options = [], Version = 1,
            State = index == 8 ? InteractionStates.Pending : InteractionStates.Closed,
            CreatedAt = template.CreatedAt.AddSeconds(index + 1), ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5)
        }).ToDictionary(card => card.InteractionId);
        var page = new PageResult<MessageView>
        {
            Items = cards.Values.Select(card => template with
            {
                MessageId = card.MessageId, ThreadId = card.MessageId, Kind = "interaction",
                InteractionId = card.InteractionId, Body = card.Title, CreatedAt = card.CreatedAt,
                DesktopInteraction = inlineCards ? card : null
            }).ToArray(),
            NextCursor = "fixed-older-page"
        };
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        var pageReads = 0;
        async Task<InteractionView> ReadCard(Guid id, CancellationToken token)
        {
            Interlocked.Increment(ref reads);
            await release.Task.WaitAsync(token);
            return cards[id];
        }
        fixture.QueryOverride = (method, args) =>
        {
            if (method == "GetInteractionAsync") return ReadCard((Guid)args![1]!, (CancellationToken)args[2]!);
            if (method != "GetMessagesAsync") return null;
            Interlocked.Increment(ref pageReads);
            return Task.FromResult(page);
        };
        using var connection = new ProjectConnection(fixture.Gateway, group, Dispatcher.CurrentDispatcher, _ => { });
        var opening = connection.StartAsync();
        if (!inlineCards)
        {
            await Until(() => Volatile.Read(ref reads) > 0);
            var preparedBeforeDisplay = group.IsHistoryLoading;
            release.TrySetResult();
            Assert(preparedBeforeDisplay, "first history was exposed while its approval rows still had unknown states");
        }
        await opening.WaitAsync(TimeSpan.FromSeconds(5));

        Assert(pageReads == 1 && (!inlineCards || reads == 0), "opening loaded an older page or issued redundant card reads");
        var run = group.TimelineItems.OfType<ApprovalRunViewModel>().SingleOrDefault();
        Assert(!group.IsHistoryLoading && run is { IsCardExpanded: false, Cards.Count: 8 },
            "historical approval run must be grouped before the first history is ready");
        var pending = group.TimelineItems.OfType<InteractionCardViewModel>().Single();
        Assert(pending.IsPending && pending.IsCardExpanded, "a pending approval must stay visible and open");
        Assert(group.TimelineItems.OfType<HistoryEdgeViewModel>().Single().HasMore, "first page lost its older history cursor");
    }

    private static async Task CheckDiscoveredBranchLoadFailureAsync()
    {
        using var fixture = new Fixture();
        var group = fixture.Groups[0];
        var data = fixture.Data[0];
        var primaryId = Guid.NewGuid();
        var branchId = Guid.NewGuid();
        data.Project = data.Project with { ActiveBranchId = primaryId, BranchRevision = 1 };
        group.PreferredBranchId = branchId;
        var pageGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failPage = true;
        var branchReads = 0;
        fixture.QueryOverride = (method, args) =>
        {
            if (method == "GetConversationBranchesAsync") return Task.FromResult(new ConversationBranchesView
            {
                ProjectId = data.Project.ProjectId, ActiveBranchId = primaryId, BranchRevision = 1,
                Branches = new[] { primaryId, branchId }.Select((id, index) => new ConversationBranchView
                {
                    BranchId = id, ProjectId = data.Project.ProjectId, Ordinal = index + 1,
                    Title = "fixed initial branch " + index, IsActive = id == primaryId,
                    MessageCount = data.Messages.Count, CreatedAt = data.Project.CreatedAt,
                    LastActiveAt = data.Project.CreatedAt, Version = 1
                }).ToArray()
            });
            if (method != "GetBranchMessagesAsync") return null;
            Interlocked.Increment(ref branchReads);
            return ReadPageAsync();
        };
        async Task<PageResult<MessageView>> ReadPageAsync()
        {
            await pageGate.Task;
            if (failPage) throw new IOException("fixed discovered branch page failure");
            return new PageResult<MessageView>
                {
                    Items = data.Messages.Select(message => message with { BranchId = branchId }).ToArray(), NextCursor = null
                };
        }
        var errors = new List<UiError?>();
        using (var connection = new ProjectConnection(fixture.Gateway, group, Dispatcher.CurrentDispatcher, errors.Add))
        {
            var start = connection.StartAsync();
            await Until(() => connection.ShownBranch == branchId && branchReads > 0);
            pageGate.SetResult();
            await start;
            Assert(branchReads > 0 && connection.ShownBranch == branchId, "fixture did not discover and read the initial branch");
            Assert(!connection.IsLoaded && errors.Any(error => error is not null), "failed branch page was not reported");
            Assert(!group.IsHistoryLoading, "failed page after initial branch discovery left history loading forever");
            Assert(!group.Items.OfType<MessageItemViewModel>().Any(), "failed branch load exposed speculative messages");
        }

        failPage = false;
        using var retry = new ProjectConnection(fixture.Gateway, group, Dispatcher.CurrentDispatcher, errors.Add);
        Assert(group.IsHistoryLoading, "replacement connection did not begin a fresh history load");
        await retry.StartAsync();
        Assert(retry.IsLoaded && !group.IsHistoryLoading && retry.ShownBranch == branchId,
            "retry did not finish the discovered branch history");
        Assert(group.Items.OfType<MessageItemViewModel>().Count() == data.Messages.Count,
            "retry lost the branch messages");
    }
}
