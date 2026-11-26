using System.Collections.Specialized;
using System.Reflection;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.Data;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Contracts.Queries;

internal static partial class ConversationBranchChecks
{
    public static void CheckPhase2BranchLoads()
    {
        CheckChunkSwitch();
        CheckReloadFailure();
        CheckPendingFailureDuringRebuild();
        CheckInitialUnreadReplay();
    }

    private static void CheckChunkSwitch()
    {
        using var hub = new BranchHub();
        hub.Messages[hub.B1] = Enumerable.Range(0, 72).Select(index =>
        {
            var id = Guid.NewGuid();
            return hub.Messages[hub.B1][0] with
                { MessageId = id, ThreadId = id, Body = "SYNTHETIC_CHUNK_" + index, CreatedAt = DateTimeOffset.UtcNow.AddMinutes(index - 80) };
        }).ToList();
        hub.Messages[hub.B2] = [];
        var held = new TaskCompletionSource<PageResult<MessageView>>(TaskCreationOptions.RunContinuationsAsynchronously);
        hub.HoldBranchPage = (hub.B1, held);
        var group = new GroupViewModel("合成批次切换", "固定测试", [Colors.Teal, Colors.CadetBlue], [],
            new ProjectMessageChannel(hub.Gateway, hub.ProjectId)) { ProjectId = hub.ProjectId };
        using var connection = new ProjectConnection(hub.Gateway, group, Dispatcher.CurrentDispatcher, _ => { });
        var start = connection.StartAsync();
        Pump(group.Branches!.RefreshAsync());
        var switched = false;
        group.Items.CollectionChanged += (_, _) =>
        {
            if (switched || group.Items.OfType<MessageItemViewModel>().Count() != 32) return;
            switched = true;
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, () =>
            {
                group.Branches.RequestSwitchCommand.Execute(group.Branches.Branches.Single(row => row.BranchId == hub.B2));
                Assert(!group.Items.OfType<MessageItemViewModel>().Any(), "branch switch did not synchronously hide the previous chunk");
            });
        };
        held.SetResult(new PageResult<MessageView> { Items = hub.Messages[hub.B1] });
        Pump(start);
        Assert(switched && connection.IsLoaded && group.Branches.ViewedBranchId == hub.B2 && !group.Items.OfType<MessageItemViewModel>().Any()
            && !group.IsHistoryLoading, "a chunked first load committed an old branch or left initialization incomplete");
    }

    private static void CheckReloadFailure()
    {
        using var hub = new BranchHub();
        var group = new GroupViewModel("合成重载失败", "固定测试", [Colors.Teal, Colors.CadetBlue], [],
            new ProjectMessageChannel(hub.Gateway, hub.ProjectId)) { ProjectId = hub.ProjectId };
        using var connection = new ProjectConnection(hub.Gateway, group, Dispatcher.CurrentDispatcher, _ => { });
        Pump(connection.StartAsync());
        Pump(group.Branches!.RefreshAsync());
        var failed = new MessageItemViewModel(null, "SYNTHETIC_FAILED_DRAFT", DateTimeOffset.UtcNow, SendState.Failed);
        group.AppendTimeline(failed, failed.CreatedAt);
        var held = new TaskCompletionSource<PageResult<MessageView>>(TaskCreationOptions.RunContinuationsAsynchronously);
        hub.HoldBranchPage = (hub.B2, held);
        group.Branches.RequestSwitchCommand.Execute(group.Branches.Branches.Single(row => row.BranchId == hub.B2));
        Assert(!group.Items.OfType<MessageItemViewModel>().Any() && group.Draft == failed.Body && group.IsHistoryLoading,
            "switch did not clear immediately or recover the failed draft before clearing");
        held.SetException(new InvalidOperationException("SYNTHETIC_PAGE_FAILURE"));
        WaitFor(() => hub.BranchPageCalls.Count(branch => branch == hub.B2) >= 2 && !group.IsHistoryLoading, "branch retry after failed page", 10000);
        Assert(Bodies(group).SequenceEqual(hub.Messages[hub.B2].Select(message => message.Body)) && group.Draft == failed.Body,
            "failed reload exposed the old branch or duplicated the recovered draft");
    }

    private static void CheckPendingFailureDuringRebuild()
    {
        using var hub = new BranchHub();
        var channel = new Phase2HeldChannel();
        var group = new GroupViewModel("合成重建中的发送", "固定测试", [Colors.Teal, Colors.CadetBlue], [], channel) { ProjectId = hub.ProjectId };
        using var connection = new ProjectConnection(hub.Gateway, group, Dispatcher.CurrentDispatcher, _ => { });
        Pump(connection.StartAsync());
        group.Draft = "SYNTHETIC_PENDING_REBUILD";
        group.SendCommand.Execute(null);
        var sent = channel.Sent ?? throw new InvalidOperationException("pending rebuild fixture did not send");
        var page = new PageResult<MessageView>
        {
            Items = Enumerable.Range(0, 72).Select(index =>
            {
                var id = Guid.NewGuid();
                return hub.Messages[hub.B1][0] with
                {
                    MessageId = id, ThreadId = id, Body = "SYNTHETIC_REBASE_" + index,
                    CreatedAt = DateTimeOffset.UtcNow.AddMinutes(index - 80)
                };
            }).ToList()
        };
        var queued = false;
        group.Items.CollectionChanged += (_, _) =>
        {
            if (queued || group.Items.OfType<MessageItemViewModel>().Count() != 32) return;
            queued = true;
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Normal,
                () => channel.Complete(new SendOutcome(SendState.Failed, Error: "SYNTHETIC_REBUILD_FAILURE")));
        };
        var rebuild = (Task<bool>)typeof(ProjectConnection).GetMethod("BuildTimelineAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(connection, [Array.Empty<TaskSummaryView>(), page, true, null])!;
        Pump(rebuild);
        WaitFor(() => sent.IsFailed, "pending failure during same-branch build");
        Assert(group.Items.Contains(sent) && group.Draft.Length == 0 && queued,
            "temporary removal during a same-branch rebuild recovered the draft and duplicated its failed bubble");
    }

    private sealed class Phase2HeldChannel : IMessageChannel
    {
        private readonly TaskCompletionSource<SendOutcome> result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public MessageItemViewModel? Sent { get; private set; }
        public Task<SendOutcome> SendAsync(MessageItemViewModel message) { Sent = message; return result.Task; }
        public void Complete(SendOutcome outcome) => result.SetResult(outcome);
    }

    private static void CheckInitialUnreadReplay()
    {
        using var hub = new BranchHub();
        hub.ServerSideSwitch(hub.B1, emit: true); // sequence 1 is the persisted read baseline
        void Emit(Guid branch, bool retry = false)
        {
            var id = Guid.NewGuid();
            var payload = JsonSerializer.Serialize(new
            {
                branch_id = branch, message_id = id, thread_id = id, author_agent_id = Guid.NewGuid(),
                retry_of_event_id = retry ? Guid.NewGuid().ToString() : null
            });
            typeof(BranchHub).GetMethod("Emit", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(hub, ["message.created", id, payload]);
        }
        Emit(hub.B2);
        Emit(hub.B1);
        Emit(hub.B2, retry: true);
        var group = new GroupViewModel("合成初载未读", "固定测试", [Colors.Teal, Colors.CadetBlue], [],
            new ProjectMessageChannel(hub.Gateway, hub.ProjectId)) { ProjectId = hub.ProjectId };
        group.RestoreReadThrough(1);
        group.RestoreBranchReadThrough(new Dictionary<Guid, long> { [hub.B1] = 1, [hub.B2] = 1 });
        using var connection = new ProjectConnection(hub.Gateway, group, Dispatcher.CurrentDispatcher, _ => { });
        Pump(connection.StartAsync());
        WaitFor(() => group.UnreadCount == 1, "old branch message replayed for unread only");
        Assert(group.ReadThroughForBranch(hub.B1) >= 3 && group.ReadThroughForBranch(hub.B2) == 1 && group.ReplyCues.Count == 0,
            "startup replay lost other-branch unread, counted a retry, or replayed old conversation state");
    }
}
