using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Specialized;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.Data;
using HarnessHub.Client.Data.Local;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.Views.Shell;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Events;
using HarnessHub.Contracts.Interactions;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Telemetry;

internal static partial class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/HarnessHub.Client;component/Themes/Theme.xaml")
        });
        try
        {
            if (args.Contains("--search-only"))
            {
                Pump(CheckSearchNavigationAsync());
                Console.WriteLine("PASS: global search selection, live message and thread navigation");
                return 0;
            }
            if (args.Contains("--initial-approval-history-only"))
            {
                Pump(CheckInitialApprovalHistoryAsync());
                Console.WriteLine("PASS: first history page groups settled approvals before exposing the timeline");
                return 0;
            }
            if (args.Contains("--last-chat-window-only"))
            {
                Pump(CheckLastChatWindowAsync());
                Console.WriteLine("PASS: main, independent chats and pinned branches survive restart and tray restore, excluding manually closed windows");
                return 0;
            }
            if (args.Contains("--history-loading-only"))
            {
                Pump(CheckHistoryLoadingAsync());
                Console.WriteLine("PASS: initial history loading, branch discovery failure, retry and owner cancellation isolation");
                return 0;
            }
            if (args.Contains("--blocked-handoff-only"))
            {
                Pump(CheckBlockedHandoffAsync());
                Console.WriteLine("PASS: blocked message query retains unread through watcher handoff and becomes read only after application");
                return 0;
            }
            if (args.Contains("--remote-refresh-only"))
            {
                Pump(CheckRemoteRefreshAsync());
                return 0;
            }
            if (args.Contains("--group-settings-only"))
            {
                Pump(CheckGroupNotificationsAsync());
                Console.WriteLine("PASS: group edit preserves the stored default branch and branch notification setting");
                return 0;
            }
            if (args.Contains("--unread-only"))
            {
                Pump(CheckUnreadAsync());
                Console.WriteLine("PASS: repeat-click unread clear, no watcher for the open conversation, read-through fences old events");
                return 0;
            }
            if (args.Contains("--popout-unread-only"))
            {
                Pump(CheckPopOutUnreadAsync());
                Console.WriteLine("PASS: a visible branch window acknowledges its own messages and preserves other branches' unread badges");
                return 0;
            }
            if (args.Contains("--message-pipeline-baseline"))
            {
                Pump(MessagePipelineBaselineChecks.RunAsync(verifyFixed: false));
                return 0;
            }
            if (args.Contains("--message-pipeline-verify"))
            {
                Pump(MessagePipelineBaselineChecks.RunAsync(verifyFixed: true));
                return 0;
            }
            Pump(CheckAsync());
            Console.WriteLine("PASS: group notification settings, bounded dormant connections, unchanged timeline/member/history identity, unified delegation isolation, unread handoff, send retry, interrupted first load, late catch-up, delete and shutdown races");
            return 0;
        }
        finally { app.Shutdown(); }
    }

    private static async Task CheckAsync()
    {
        await CheckRemoteRefreshAsync();
        await CheckSearchNavigationAsync();
        await CheckSessionOverviewAsync();
        await CheckSessionOverviewAsync(direct: true);
        await CheckHistoryLoadingAsync();
        await CheckInitialApprovalHistoryAsync();
        await CheckLastChatWindowAsync();
        await CheckPopOutUnreadAsync();
        await CheckApprovalResetAsync();
        await CheckOperationApprovalAsync();
        await CheckGroupNotificationsAsync();
        using (var fixture = new Fixture())
        {
            var first = fixture.Groups[0];
            fixture.Shell.SelectedGroup = first;
            await Until(() => fixture.Connection?.IsLoaded == true);
            var connection = fixture.Connection!;
            var edge = first.Items.OfType<HistoryEdgeViewModel>().Single();
            edge.LoadCommand.Execute(null);
            await Until(() => first.Items.OfType<MessageItemViewModel>().Count() == 3);
            var messages = first.Items.OfType<MessageItemViewModel>().ToArray();
            var member = first.Members.Single();
            Assert(member.LifetimeCostText == "估算 USD 0.1（部分）", "first group snapshot lost friend lifetime");
            Assert(!first.Items.OfType<TaskCardViewModel>().Any(), "group timeline duplicated delegation catalogue cards");
            first.Draft = "fixed local retry fixture";
            first.SendCommand.Execute(null);
            await Until(() => first.Items.OfType<MessageItemViewModel>().Any(message => message.IsFailed));
            var failed = first.Items.OfType<MessageItemViewModel>().Single(message => message.IsFailed);
            var resets = 0;
            first.Items.CollectionChanged += (_, change) => { if (change.Action == NotifyCollectionChangedAction.Reset) resets++; };

            fixture.Shell.SelectedGroup = fixture.Groups[1];
            await Until(() => fixture.Connection?.IsLoaded == true && fixture.Streams.Active(first.ProjectId!.Value) == 1);
            fixture.Data[0].MemberName = "updated fixed friend";
            fixture.Data[0].Member = fixture.Data[0].Member with { LifetimeCost = fixture.Data[0].Member.LifetimeCost! with
                { UpdatedAt = DateTimeOffset.UtcNow.AddSeconds(1), Estimate = fixture.Data[0].Member.LifetimeCost!.Estimate with
                    { Amounts = [new ReceiverCostAmount { Currency = "USD", Amount = "0.25" }] } } };
            fixture.Data[0].DetailNumber = 2;
            fixture.AddMessage(0);
            fixture.AddEvent(0, "review.created", fixture.Data[0].Task.TaskId);
            await Until(() => first.UnreadCount == 1);
            var snapshots = fixture.Data[0].SnapshotReads;
            await Task.Delay(1150);
            Assert(fixture.Data[0].SnapshotReads == snapshots, "dormant event stream restarted runtime queries");
            Assert(fixture.Streams.Active(first.ProjectId!.Value) == 1, "dormant connection and watcher both subscribed");

            fixture.Shell.SelectedGroup = first;
            await Until(() => first.Items.OfType<MessageItemViewModel>().Count(message => !message.IsMine) == 4
                && member.Name == "updated fixed friend");
            Assert(ReferenceEquals(connection, fixture.Connection), "returning created a different connection");
            Assert(ReferenceEquals(member, first.Members.Single()), "returning replaced the author member");
            Assert(member.LifetimeCostText == "估算 USD 0.25（部分）", "existing member did not refresh lifetime from the new snapshot");
            Assert(ReferenceEquals(edge, first.Items.OfType<HistoryEdgeViewModel>().Single()), "returning replaced the history callback");
            Assert(!first.Items.OfType<TaskCardViewModel>().Any(), "resuming group timeline reintroduced duplicate delegation cards");
            Assert(messages.All(first.Items.Contains), "returning dropped already-paged message objects");
            Assert(resets == 0 && first.UnreadCount == 0, "returning reset timeline or duplicated unread");
            Assert(first.Items.Contains(failed), "returning dropped the failed local send");
            failed.RetryCommand!.Execute(null);
            await Until(() => failed.SendState == SendState.Received);
            Assert(fixture.SendKeys.Count == 2 && fixture.SendKeys[0] == fixture.SendKeys[1], "send retry changed its idempotency key");

            // Every extra visit evicts the least recently used dormant connection, never active windows.
            for (var index = 1; index <= 5; index++)
            {
                fixture.Shell.SelectedGroup = fixture.Groups[index];
                await Until(() => fixture.Connection?.IsLoaded == true);
            }
            Assert(CountField(fixture.Shell, "dormant") == 3, "dormant cache is not bounded to three");
            fixture.Shell.SelectedGroup = first;
            await Until(() => fixture.Connection?.IsLoaded == true);
            Assert(!ReferenceEquals(connection, fixture.Connection), "least recently used connection was not evicted");
            var lateErrors = 0;
            fixture.Shell.ConnectionErrorChanged += (_, _) => lateErrors++;
            ((Action<UiError?>)Field(connection, "reportStatus")!)(UiError.From(new IOException("fixed late error")));
            Assert(lateErrors == 0, "evicted connection reported an error through its replacement");
        }

        await CheckUnreadAsync();

        // Receiving an event is not reading its body: the query may still be blocked when we leave.
        await CheckBlockedHandoffAsync();

        // A message page can include a newer message whose event has not reached this stream yet.
        using (var fixture = new Fixture())
        {
            var group = fixture.Groups[0];
            fixture.Shell.SelectedGroup = group;
            await Until(() => fixture.Connection?.IsLoaded == true);
            fixture.Data[0].BlockMessages = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            fixture.Data[0].HoldAfter = 4;
            fixture.AddMessage(0);
            await Until(() => fixture.Data[0].BlockedMessageReads > 0);
            fixture.AddMessage(0);
            var catchUp = fixture.Connection!.ResyncAsync();
            fixture.Data[0].BlockMessages!.TrySetResult();
            await catchUp;
            await Until(() => group.Items.OfType<MessageItemViewModel>().Count() == 4);
            fixture.Shell.SelectedGroup = fixture.Groups[1];
            fixture.Data[0].HoldAfter = null;
            await Task.Delay(400);
            Assert(group.UnreadCount == 0, "watcher counted a read-ahead message already displayed in the page");
        }

        // Project-list reload must not bypass the slow cancellation handoff with a fresh tail snapshot.
        using (var fixture = new Fixture { Streams = { CleanupDelay = 500 } })
        {
            var group = fixture.Groups[0];
            fixture.Shell.SelectedGroup = group;
            await Until(() => fixture.Connection?.IsLoaded == true && fixture.Streams.Starts(group.ProjectId!.Value) == 1);
            fixture.Shell.SelectedGroup = fixture.Groups[1];
            fixture.AddMessage(0);
            await (Task)Invoke(fixture.Shell, "LoadProjectsAsync", new object?[] { null })!;
            await Task.Delay(120);
            Assert(fixture.Streams.Starts(group.ProjectId!.Value) == 1, "list reload bypassed pending watcher handoff");
            await Until(() => group.UnreadCount == 1 && fixture.Streams.Starts(group.ProjectId!.Value) == 2);
        }

        using (var fixture = new Fixture())
        {
            fixture.BlockProjects = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var listing = (Task)Invoke(fixture.Shell, "LoadProjectsAsync", new object?[] { null })!;
            await Until(() => fixture.ProjectListReads > 0);
            fixture.Shell.Shutdown();
            fixture.BlockProjects.TrySetResult();
            await listing;
            await Task.Delay(100);
            Assert(CountField(fixture.Shell, "live") == 0 && CountField(fixture.Shell, "watchers") == 0
                && fixture.Streams.TotalActive == 0, "late project list restarted subscriptions after shutdown");
        }

        // An in-flight first load is cancelled rather than cached and can be started again.
        using (var fixture = new Fixture())
        {
            fixture.Data[0].BlockSnapshot = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            fixture.Shell.SelectedGroup = fixture.Groups[0];
            await Until(() => fixture.Data[0].SnapshotReads > 0);
            var interrupted = fixture.Connection;
            fixture.Shell.SelectedGroup = fixture.Groups[1];
            fixture.Data[0].BlockSnapshot!.TrySetResult();
            fixture.Shell.SelectedGroup = fixture.Groups[0];
            await Until(() => fixture.Connection?.IsLoaded == true);
            Assert(!ReferenceEquals(interrupted, fixture.Connection), "unfinished connection entered dormant cache");
        }

        // A catch-up already waiting on IO must not append/reset after the connection is parked.
        using (var fixture = new Fixture())
        {
            fixture.Shell.SelectedGroup = fixture.Groups[0];
            await Until(() => fixture.Connection?.IsLoaded == true);
            var group = fixture.Groups[0];
            var connection = fixture.Connection!;
            var count = group.Items.Count;
            fixture.Data[0].BlockMessages = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            fixture.AddMessage(0);
            var catchUp = connection.ResyncAsync();
            await Until(() => fixture.Data[0].BlockedMessageReads > 0);
            fixture.Shell.SelectedGroup = fixture.Groups[1];
            fixture.Data[0].BlockMessages!.TrySetResult();
            await catchUp;
            Assert(group.Items.Count == count, "late catch-up mutated dormant timeline");
            fixture.Shell.SelectedGroup = group;
            await Until(() => group.Items.OfType<MessageItemViewModel>().Count() == 3);
            Assert(ReferenceEquals(connection, fixture.Connection), "late catch-up prevented reuse");
        }

        using (var fixture = new Fixture { Streams = { CleanupDelay = 200 } })
        {
            fixture.Shell.SelectedGroup = fixture.Groups[0];
            await Until(() => fixture.Connection?.IsLoaded == true && fixture.Streams.Active(fixture.Groups[0].ProjectId!.Value) == 1);
            fixture.Shell.SelectedGroup = fixture.Groups[1];
            fixture.Shell.SelectedGroup = fixture.Groups[0];
            fixture.Shell.SelectedGroup = fixture.Groups[1];
            await Until(() => fixture.Streams.Active(fixture.Groups[0].ProjectId!.Value) == 1);
            fixture.AddMessage(0);
            await Until(() => fixture.Groups[0].UnreadCount == 1);
            await Task.Delay(300);
            Assert(fixture.Groups[0].UnreadCount == 1, "late old suspension duplicated watcher unread");
            Invoke(fixture.Shell, "RemoveConversation", fixture.Groups[0]);
            await Task.Delay(300);
            Assert(fixture.Streams.Active(fixture.Groups[0].ProjectId!.Value) == 0, "deleted dormant conversation retained subscription");
            fixture.Shell.SelectedGroup = fixture.Groups[2];
            await Until(() => fixture.Connection?.IsLoaded == true);
            fixture.Shell.SelectedGroup = fixture.Groups[3];
            fixture.Shell.Shutdown();
            await Task.Delay(400);
            Assert(CountField(fixture.Shell, "watchers") == 0 && CountField(fixture.Shell, "dormant") == 0,
                "late suspension resurrected watcher after shutdown");
            Assert(fixture.Streams.TotalActive == 0, "shutdown leaked subscription");
        }
    }

    /// <summary>
    /// 2026-11-08: clicking the already selected conversation clears its badge, no watcher runs for the open conversation,
    /// and an old event cannot raise the badge again after the read-through sequence was recorded.
    /// </summary>
    private static async Task CheckUnreadAsync()
    {
        using (var fixture = new Fixture())
        {
            var group = fixture.Groups[0];
            fixture.Shell.SelectedGroup = group;
            await Until(() => fixture.Connection?.IsLoaded == true && fixture.Streams.Active(group.ProjectId!.Value) == 1);
            var active = fixture.Streams.Active(group.ProjectId!.Value);
            Invoke(fixture.Shell, "Watch", group, null, null);
            await Task.Delay(150);
            Assert(fixture.Streams.Active(group.ProjectId!.Value) == active, "a watcher subscribed to the open conversation");

            group.UnreadCount = 4;
            fixture.Shell.OpenConversation(group);
            Assert(group.UnreadCount == 0, "a repeat click on the open conversation did not clear its unread badge");
            group.MarkRead(throughSeq: 7);
            Assert(group.UnreadCount == 0 && group.ReadThroughSeq == 7, "mark-read did not record the read-through sequence");
            group.MarkRead(throughSeq: 6);
            Assert(group.ReadThroughSeq == 7, "the read-through sequence moved backwards");

            using var watcher = new GroupWatcher(fixture.Gateway, group, Dispatcher.CurrentDispatcher);
            var author = group.Members.Single().AgentId;
            ProjectEventView Seen(long seq) => new()
            {
                Seq = seq, EventId = Guid.NewGuid(), ProjectId = group.ProjectId!.Value, Type = "message.created",
                EntityId = Guid.NewGuid(), CreatedAt = DateTimeOffset.UtcNow,
                Payload = JsonSerializer.SerializeToElement(new { author_agent_id = author })
            };
            // Match GroupWatcher.RunAsync: capture the gateway generation for this stream.
            var streamGeneration = fixture.Gateway.Generation;
            Invoke(watcher, "Handle", Seen(7), streamGeneration);
            await Task.Delay(120);
            Assert(group.UnreadCount == 0, "an event at the read-through sequence raised unread again");
            Invoke(watcher, "Handle", Seen(8), streamGeneration);
            await Until(() => group.UnreadCount == 1);
            // This event was injected directly into the watcher, outside the live connection's real
            // cursor. Settle that independent replay fixture before exercising physical row clicks.
            group.MarkRead(throughSeq: 8);

            // 2026-11-08 review P2: leaving a conversation whose first snapshot is still blocked must still hand it to
            // an unread watcher. Connect used to Release while connectedGroup still named the old group, so Watch skipped
            // it and a message arriving while B was open never raised A's badge.
        using (var blocked = new Fixture())
        {
            var first = blocked.Groups[0];
            var second = blocked.Groups[1];
            blocked.Data[0].BlockSnapshot = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            blocked.Shell.SelectedGroup = first;
            await Until(() => blocked.Data[0].SnapshotReads > 0 && blocked.Data[0].BlockSnapshot is not null);
            blocked.Shell.SelectedGroup = second;
            await Until(() => blocked.Connection?.IsLoaded == true);
            blocked.Data[0].BlockSnapshot!.TrySetResult();
            await Until(() => blocked.Streams.Starts(first.ProjectId!.Value) >= 1);
            blocked.AddMessage(0);
            await Until(() => first.UnreadCount == 1);
        }

            // The whole avatar row (Shell / Halo edges), not only the inner content Grid, must clear the
            // badge; right-click must still leave it alone. The selected row's highlight edge is the click target here.
            var rail = new GroupRail { DataContext = fixture.Shell };
            var railWindow = new Window
            {
                Content = rail, Width = 320, Height = 620, ShowActivated = false, ShowInTaskbar = false,
                Title = "HarnessHub synthetic rail unread hit test"
            };
            railWindow.Show();
            try
            {
                Drain();
                var list = (ListBox)rail.FindName("RailList");
                fixture.Shell.SelectedGroup = group;
                var entry = fixture.Shell.RailEntries.Single(item => ReferenceEquals(item.Group, group));
                list.SelectedItem = entry;
                Drain();
                var item = list.ItemContainerGenerator.ContainerFromItem(entry) as ListBoxItem;
                Assert(item is not null, "the selected rail row was not realized");
                item!.ApplyTemplate();
                var shell = (Grid)item.Template.FindName("Shell", item);
                var halo = (Border)item.Template.FindName("Halo", item);
                Assert(item.IsSelected && halo.IsVisible && item.IsAncestorOf(halo) && item.IsAncestorOf(shell)
                    && halo.Opacity > 0 && shell.ActualHeight >= 74,
                    "the selected avatar row's highlight / padding is not part of the clickable item");

                group.UnreadCount = 3;
                item.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                    { RoutedEvent = UIElement.PreviewMouseLeftButtonDownEvent });
                Drain();
                Assert(group.UnreadCount == 0, "a click on the selected row's whole-row surface did not clear unread");

                group.UnreadCount = 2;
                item.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Right)
                    { RoutedEvent = UIElement.PreviewMouseRightButtonDownEvent });
                Drain();
                Assert(group.UnreadCount == 2, "a right-click on the row cleared unread");
            }
            finally
            {
                railWindow.Close();
                Drain();
            }
        }
    }

    private static async Task CheckSessionOverviewAsync(bool direct = false)
    {
        using var fixture = new Fixture(direct);
        var data = fixture.Data[0];
        var group = fixture.Groups[0];
        var membership = Guid.NewGuid();
        data.Member = data.Member with { MembershipId = membership, ParticipationConnectorId = Guid.NewGuid(), Receiver = Report(120) };
        fixture.Shell.SelectedGroup = group;
        await Until(() => fixture.Connection?.IsLoaded == true && group.Overview?.Input.Value == 120);
        if (direct)
        {
            Assert(fixture.Shell.IsOverviewTab && fixture.Shell.RightPanelTitle == "全景与文件资源",
                "private chat lost its default overview or shared-panel description");
            fixture.Shell.IsOverviewTab = true;
            Assert(fixture.Shell.IsOverviewTab && group.Overview!.ScopeText == group.DirectFriend!.Name,
                "private chat could not select its own current session overview");
        }
        Assert(group.OverviewScopes is [ { IsWholeGroup: true } ],
            "overview offered a retired friend/task/run scope");
        var member = group.Members.Single();
        Assert(group.Overview!.ScopeText == (direct ? member.Name : group.SelectedOverviewScope.Label) && group.Overview.CostLines.Single() == "USD 0.02" && fixture.UsageReads == 0,
            "whole-conversation overview queried the task ledger or retained another scope");
        lock (data.Sync) { data.MemberName = "fixed renamed scope"; data.Member = data.Member with { Receiver = Report(240) }; }
        fixture.AddEvent(0, "receiver.reported", data.Member.AgentId);
        await Until(() => group.Overview?.Input.Value == 240 && (!direct || group.Overview.ScopeText == data.MemberName));
        Assert(ReferenceEquals(member, group.Members.Single()) && group.SelectedOverviewScope.IsWholeGroup,
            "runtime refresh replaced the current member or changed overview scope");
        lock (data.Sync) data.Member = data.Member with { Receiver = null, Workspace = new ReceiverWorkspaceView
        {
            Generation = 1, RequestId = Guid.NewGuid(), State = "pending", HistoryAfterEventSeq = 0
        } };
        fixture.AddEvent(0, "receiver.reported", data.Member.AgentId);
        await Until(() => group.Overview?.Input.Value is null);
        Assert(group.Overview!.CostFullText == "--" && group.SelectedOverviewScope.IsWholeGroup,
            "new generation reused old session or lifetime fees");
        lock (data.Sync) data.Member = data.Member with { Archived = true };
        fixture.AddEvent(0, "member.removed", data.Member.AgentId);
        await Until(() => group.Members.Count == 0 && group.SelectedOverviewScope.IsWholeGroup);
        Assert(group.Overview!.Input.Value is null && fixture.UsageReads == 0,
            "overview counted the departed historical author or queried stale ledger totals");
        Console.WriteLine($"PASS: real {(direct ? "private" : "group")} project connection projects session overview, refreshes in place and clears new generations without ledger reads");

        static ReceiverStatusView Report(long input) => new()
        {
            Status = ReceiverStatuses.Live, Session = ReceiverSessionStates.Ready, Activity = ReceiverActivities.Idle,
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5),
            Runtime = new ReceiverRuntime
            {
                ObservedAt = DateTimeOffset.UtcNow, SessionUsage = new ReceiverRuntimeUsage
                {
                    Coverage = "self", InputTokens = Counter(input), OutputTokens = Counter(40), CachedInputTokens = Counter(60),
                    CacheWriteInputTokens = Counter(10), ReasoningOutputTokens = new CounterValue { Quality = MetricQuality.Unknown }
                },
                CostEstimates = new ReceiverCostEstimates { Session = new ReceiverCostEstimate
                {
                    Amounts = [new ReceiverCostAmount { Currency = "USD", Amount = "0.02" }],
                    Quality = "estimated", Completeness = "complete", Source = "receiver.configured_prices"
                } }
            }
        };
        static CounterValue Counter(long value) => new() { Value = value, Quality = MetricQuality.Reported, Source = "fixed.session" };
    }

    private static async Task CheckHistoryLoadingAsync()
    {
        using (var fixture = new Fixture())
        {
            var group = fixture.Groups[0];
            var data = fixture.Data[0];
            data.BlockSnapshot = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            data.BlockMessages = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var connection = new ProjectConnection(fixture.Gateway, group, Dispatcher.CurrentDispatcher, _ => { });
            Assert(group.IsHistoryLoading, "new connection did not synchronously mark history loading");
            var start = connection.StartAsync();
            await Until(() => data.SnapshotReads > 0);
            Assert(group.IsHistoryLoading && group.Items.Count == 0, "snapshot wait exposed an unfinished history");
            data.BlockSnapshot!.TrySetResult();
            await Until(() => data.BlockedMessageReads > 0);
            Assert(group.IsHistoryLoading && !connection.IsLoaded, "message-page wait ended loading prematurely");
            data.BlockMessages!.TrySetResult();
            await start;
            Assert(connection.IsLoaded && !group.IsHistoryLoading, "built timeline did not finish history loading");

            var blockedReads = data.BlockedMessageReads;
            data.BlockMessages = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var warm = connection.ResyncAsync();
            await Until(() => data.BlockedMessageReads > blockedReads);
            Assert(!group.IsHistoryLoading, "incremental warm resync hid already-readable history");
            data.BlockMessages!.TrySetResult();
            await warm;
            await connection.SuspendAsync();
            await connection.ResumeAsync(background: false);
            Assert(!group.IsHistoryLoading, "warm resume restarted initial history loading");
        }

        using (var fixture = new Fixture())
        {
            var group = fixture.Groups[0];
            var data = fixture.Data[0];
            data.BlockSnapshot = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var old = new ProjectConnection(fixture.Gateway, group, Dispatcher.CurrentDispatcher, _ => { });
            var oldStart = old.StartAsync();
            await Until(() => data.SnapshotReads > 0);
            old.Dispose();
            Assert(!group.IsHistoryLoading, "disposing the current initial load left the spinner running");
            data.BlockSnapshot = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var fresh = new ProjectConnection(fixture.Gateway, group, Dispatcher.CurrentDispatcher, _ => { });
            var freshStart = fresh.StartAsync();
            await oldStart;
            Assert(group.IsHistoryLoading, "cancelled old Start finally cleared the new history owner");
            old.Dispose();
            Assert(group.IsHistoryLoading, "old Dispose cleared the new history owner");
            data.BlockSnapshot!.TrySetResult();
            await freshStart;
            Assert(fresh.IsLoaded && !group.IsHistoryLoading, "replacement history did not complete normally");
        }

        foreach (var failSnapshot in new[] { true, false })
        {
            using var fixture = new Fixture();
            var group = fixture.Groups[0];
            fixture.Data[0].FailSnapshot = failSnapshot;
            fixture.Data[0].FailMessages = !failSnapshot;
            var errors = new List<UiError?>();
            using var connection = new ProjectConnection(fixture.Gateway, group, Dispatcher.CurrentDispatcher, errors.Add);
            await connection.StartAsync();
            Assert(!connection.IsLoaded && !group.IsHistoryLoading && errors.Any(error => error is not null),
                "initial-load failure did not finish the spinner and report its existing error");
        }
        await CheckDiscoveredBranchLoadFailureAsync();
    }

    private static async Task CheckApprovalResetAsync()
    {
        using (var fixture = new Fixture())
        {
            fixture.AddApproval(0);
            var data = fixture.Data[0];
            fixture.Shell.SelectedGroup = fixture.Groups[0];
            await Until(() => fixture.Groups[0].Items.OfType<InteractionCardViewModel>().Any(card => card.IsLoaded));
            var card = fixture.Groups[0].Items.OfType<InteractionCardViewModel>().Single();
            Assert(card.CanResetSession, "current session card has no reset action");
            card.RequestResetCommand.Execute(null);
            Assert(fixture.SessionRequests.Count == 0, "confirmation opened by resetting immediately");
            card.ConfirmResetCommand.Execute(null);
            await Until(() => fixture.SessionRequests.Count == 1 && !card.IsBusy);
            var request = fixture.SessionRequests.Single();
            Assert(request.MembershipId == data.Member.MembershipId && request.ExpectedGeneration == 4 && !request.ChangeWorkspace
                && request.ExpectedReceiverInstanceId == data.Interaction!.ReceiverContext!.ReceiverInstanceId
                && request.ExpectedConnectorId == data.Interaction.RequesterConnectorId,
                "approval reset targeted another member/generation or changed its directory");
            Assert(card.ApprovalSessionNotice.Contains("尚未确认", StringComparison.Ordinal), "pending reset claimed revocation success");
            var workspace = data.Member.Workspace!;
            lock (data.Sync) data.Member = data.Member with { Workspace = workspace with { State = "ready", Applied = new ReceiverWorkspaceReport
                { Generation = workspace.Generation, RequestId = workspace.RequestId, State = "ready" } } };
            fixture.AddEvent(0, "receiver.reported", data.Member.AgentId);
            await Until(() => card.ApprovalSessionNotice.Contains("新会话已确认就绪", StringComparison.Ordinal));
            Assert(!card.CanResetSession && fixture.SessionRequests.Count == 1, "receipt refresh reset another native session");
            Assert(!card.NeedsReceiverRefresh, "completed approval history still requests receiver refreshes");
            var reads = data.InteractionReads;
            fixture.AddEvent(0, "receiver.reported", data.Member.AgentId);
            await Task.Delay(400);
            Assert(data.InteractionReads == reads, "a heartbeat re-read an already completed historical approval");
        }

        using (var fixture = new Fixture())
        {
            fixture.AddApproval(0);
            var data = fixture.Data[0];
            fixture.Shell.SelectedGroup = fixture.Groups[0];
            await Until(() => fixture.Groups[0].Items.OfType<InteractionCardViewModel>().Any(card => card.IsLoaded));
            var card = fixture.Groups[0].Items.OfType<InteractionCardViewModel>().Single();
            card.RequestResetCommand.Execute(null);
            // The card itself can still be current in a stale read, but the fresh members query has advanced.
            lock (data.Sync) data.Member = data.Member with { Workspace = data.Member.Workspace! with
                { Generation = 5, RequestId = Guid.NewGuid(), State = "pending" } };
            card.ConfirmResetCommand.Execute(null);
            await Until(() => !card.IsBusy && card.Error is not null);
            Assert(fixture.SessionRequests.Count == 0 && !card.CanResetSession, "stale approval card restarted a newer session");
            lock (data.Sync) data.Interaction = data.Interaction! with { ApprovalSessionState = "unavailable" };
            fixture.AddEvent(0, "receiver.reported", data.Member.AgentId);
            await Until(() => data.InteractionReads >= 3);
            Assert(fixture.SessionRequests.Count == 0, "background session refresh initiated a reset");
        }
    }

    private static async Task CheckOperationApprovalAsync()
    {
        using var fixture = new Fixture();
        fixture.AddApproval(0);
        var data = fixture.Data[0];
        lock (data.Sync) data.Interaction = data.Interaction! with
        {
            ApprovalOptions = [new InteractionApprovalOption { OptionId = "operation-grant", Scope = "operation", Label = "固定操作批准", Description = "固定请求后续命令", Fingerprint = "fixed-operation" }],
            Response = data.Interaction!.Response! with { ApprovalOptionId = "operation-grant" },
            Operation = new InteractionOperationView { OperationId = Guid.NewGuid(), SourceEventId = Guid.NewGuid(), State = "active", ApprovedSteps = 1 }
        };
        fixture.Shell.SelectedGroup = fixture.Groups[0];
        await Until(() => fixture.Groups[0].Items.OfType<InteractionCardViewModel>().Any(card => card.IsLoaded));
        var card = fixture.Groups[0].Items.OfType<InteractionCardViewModel>().Single();
        Assert(card.CanRevokeOperation && !card.CanResetSession, "operation grant has no revoke or offers context reset");
        for (var count = 2; count <= 10; count++)
        {
            lock (data.Sync) data.Interaction = data.Interaction! with { Version = data.Interaction.Version + 1,
                Operation = data.Interaction.Operation! with { ApprovedSteps = count } };
            fixture.AddEvent(0, "interaction.operation", data.Interaction.InteractionId);
            var expected = count;
            await Until(() => card.OperationStepsText.Contains($" {expected} ", StringComparison.Ordinal));
        }
        Assert(fixture.Groups[0].Items.OfType<InteractionCardViewModel>().Count() == 1, "ten steps created multiple cards");
        // A counter changed after the user saw it: compare-and-set conflict must refresh in place.
        lock (data.Sync) data.Interaction = data.Interaction! with { Version = data.Interaction.Version + 1 };
        card.RevokeOperationCommand.Execute(null);
        await Until(() => !card.IsBusy && card.Error is not null);
        Assert(card.Version == data.Interaction.Version && card.CanRevokeOperation && fixture.RevokeRequests.Count == 1,
            "revoke conflict did not refresh the same card or revoked optimistically");
        card.RevokeOperationCommand.Execute(null);
        await Until(() => !card.IsBusy && !card.CanRevokeOperation);
        Assert(fixture.RevokeRequests.Count == 2 && fixture.RevokeRequests[1].InteractionId == card.InteractionId
            && fixture.RevokeRequests[1].ExpectedVersion == card.Version - 1 && fixture.SessionRequests.Count == 0,
            "revoke targeted another operation or reset native context");
        Assert(!card.NeedsReceiverRefresh, "revoked historical card still refreshes on heartbeat");
        var reads = data.InteractionReads;
        fixture.AddEvent(0, "receiver.reported", data.Member.AgentId);
        await Task.Delay(400);
        Assert(data.InteractionReads == reads, "receiver heartbeat re-read ended operation history");
        Console.WriteLine("PASS: operation events update one ten-step card, desktop revoke CAS conflicts refresh in place and ended history avoids polling");
    }

    private static int CountField(object owner, string name) => ((IDictionary)Field(owner, name)!).Count;
    private static object? Field(object owner, string name) => owner.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(owner);
    private static object? Invoke(object owner, string name, params object?[] args) => owner.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(owner, args);
    private static void Drain()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => frame.Continue = false);
        Dispatcher.PushFrame(frame);
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is T typed) yield return typed;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }
    private static async Task Until(Func<bool> test)
    {
        var end = DateTime.UtcNow.AddSeconds(8);
        while (!test() && DateTime.UtcNow < end) await Task.Delay(10);
        Assert(test(), "timed out waiting for conversation lifecycle");
    }
    private static void Assert(bool condition, string text) { if (!condition) throw new InvalidOperationException(text); }
    private static void Pump(Task task)
    {
        var frame = new DispatcherFrame();
        _ = task.ContinueWith(_ => Dispatcher.CurrentDispatcher.BeginInvoke(() => frame.Continue = false),
            CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.FromCurrentSynchronizationContext());
        Dispatcher.PushFrame(frame); task.GetAwaiter().GetResult();
    }

    private static async Task CheckGroupNotificationsAsync()
    {
        using var fixture = new Fixture();
        const string savedDefaultBranch = "fixed/stored-default";
        fixture.Data[0].Project = fixture.Data[0].Project with { DefaultBranch = savedDefaultBranch };
        var group = fixture.Groups[0];
        fixture.Shell.SelectedGroup = group;
        await Until(() => fixture.Connection?.IsLoaded == true);
        var form = fixture.Shell.GroupSettings;
        form.Load(group);
        Assert(!form.NotifyUnmentionedMembers && !group.NotifyUnmentionedMembers, "new group opted into unmentioned notifications");
        await Submit();
        Assert(fixture.ProjectUpdates.Count == 0, "unchanged group settings issued an update");

        // 2026-11-06 (group-message-notifications.md): 群消息参与 is per branch and edited in the branch window; the group
        // settings form never sends the deprecated project-level field (= primary branch), not even when its draft changed.
        form.Load(group);
        form.NotifyUnmentionedMembers = true;
        await Submit();
        Assert(fixture.ProjectUpdates.Count == 0 && !group.NotifyUnmentionedMembers, "group settings still saved the deprecated project-level switch");
        form.Load(group);
        form.Name += " renamed";
        await Submit();
        Assert(fixture.ProjectUpdates.Count == 1 && fixture.ProjectUpdates[^1].NotifyUnmentionedMembers is null,
            "an unrelated edit sent the deprecated project-level switch");
        Assert(fixture.ProjectUpdates[^1].DefaultBranch is null && group.DefaultBranch == savedDefaultBranch,
            "editing the group name sent or cleared the stored default branch");

        // Old readers still see the service's (primary branch) value, from snapshots and events.
        fixture.Data[0].Project = fixture.Data[0].Project with { NotifyUnmentionedMembers = true, Version = group.ProjectVersion + 1 };
        group.ApplyDetails(group.Name, null, null, group.ProjectVersion + 1, notifyUnmentionedMembers: true);

        var version = group.ProjectVersion;
        group.ApplyDetails(group.Name, null, null, version - 1, notifyUnmentionedMembers: false);
        Assert(group.NotifyUnmentionedMembers, "a late old response overwrote the notification policy");
        group.ApplyDetails(group.Name, null, null, version + 1);
        Assert(group.NotifyUnmentionedMembers, "an older event without the field reset the notification policy");

        // Background watcher updates and the resumed connection both use the service's flag.
        fixture.Shell.SelectedGroup = fixture.Groups[1];
        await Until(() => fixture.Connection?.IsLoaded == true && fixture.Streams.Active(group.ProjectId!.Value) == 1);
        fixture.Data[0].Project = fixture.Data[0].Project with { NotifyUnmentionedMembers = false, Version = version + 2 };
        fixture.AddEvent(0, "project.updated", group.ProjectId!.Value, JsonSerializer.SerializeToElement(new
        {
            name = group.Name, version = version + 2, notify_unmentioned_members = false
        }));
        await Until(() => !group.NotifyUnmentionedMembers);
        fixture.Data[0].Project = fixture.Data[0].Project with { NotifyUnmentionedMembers = true, Version = version + 3 };
        fixture.Shell.SelectedGroup = group;
        await Until(() => fixture.Connection?.IsLoaded == true && group.NotifyUnmentionedMembers);

        var unseen = fixture.Groups[5];
        fixture.Data[5].Project = fixture.Data[5].Project with { NotifyUnmentionedMembers = true, Version = 2 };
        using (var watcher = new GroupWatcher(fixture.Gateway, unseen, Dispatcher.CurrentDispatcher))
        {
            watcher.Start(null);
            await Until(() => unseen.NotifyUnmentionedMembers && unseen.ProjectVersion == 2);
        }

        using (var directFixture = new Fixture(direct: true))
        {
            var direct = directFixture.Groups[0];
            directFixture.Shell.SelectedGroup = direct;
            await Until(() => directFixture.Connection?.IsLoaded == true);
            var directForm = directFixture.Shell.GroupSettings;
            directForm.Load(direct);
            directForm.NotifyUnmentionedMembers = true;
            directForm.Name += " direct edit";
            await (Task<string?>)Invoke(directFixture.Shell, "SubmitGroupSettingsAsync")!;
            Assert(!directForm.ShowsPolicies && directFixture.ProjectUpdates[^1].NotifyUnmentionedMembers is null,
                "direct chat displayed or sent a group-only policy");
        }

        Task<string?> Submit() => (Task<string?>)Invoke(fixture.Shell, "SubmitGroupSettingsAsync")!;
    }

    private sealed class Fixture : IDisposable
    {
        public Func<string, object?[]?, object?>? QueryOverride;
        public MainWindowViewModel Shell { get; }
        public List<GroupViewModel> Groups { get; } = [];
        public List<ProjectData> Data { get; } = [];
        public StreamFixture Streams { get; } = new();
        public List<string> SendKeys { get; } = [];
        public List<Guid?> SendParents { get; } = [];
        public List<RequestReceiverSessionCommand> SessionRequests { get; } = [];
        public List<RevokeInteractionApprovalCommand> RevokeRequests { get; } = [];
        public TaskCompletionSource? BlockProjects;
        public int ProjectListReads;
        public int UsageReads;
        public List<UpdateProjectCommand> ProjectUpdates { get; } = [];
        public ProjectConnection? Connection => (ProjectConnection?)Field(Shell, "connection");
        public ServiceGateway Gateway => (ServiceGateway)Field(Shell, "gateway")!;
        public Fixture(bool direct = false, UiStateStore? uiState = null, IReadOnlyList<ProjectData>? existingData = null,
            MetaEntriesView? entries = null)
        {
            var query = ServiceProxy.Make<IQueryService>((method, args) => Query(method.Name, args));
            var commands = ServiceProxy.Make<ICommandService>((method, args) =>
            {
                if (method.Name == "RevokeInteractionApprovalAsync")
                {
                    var command = (RevokeInteractionApprovalCommand)args![1]!;
                    RevokeRequests.Add(command);
                    var data = Data.Single(item => item.Project.ProjectId == (Guid)args[0]!);
                    lock (data.Sync)
                    {
                        if (data.Interaction!.InteractionId != command.InteractionId || data.Interaction.Version != command.ExpectedVersion)
                            throw new HarnessHub.Contracts.Errors.HarnessHubBusinessException(HarnessHub.Contracts.Errors.BusinessErrorCodes.VersionConflict, "Fixed conflict");
                        data.Interaction = data.Interaction with { Version = data.Interaction.Version + 1,
                            Operation = data.Interaction.Operation! with { State = "revoked" } };
                        return Task.FromResult(new CommandResult<InteractionView> { RequestId = "fixture", CommandId = Guid.NewGuid(), Data = data.Interaction });
                    }
                }
                if (method.Name != "SendMessageAsync") throw new NotSupportedException(method.Name);
                var key = ((CommandOptions)args![2]!).IdempotencyKey;
                SendKeys.Add(key);
                SendParents.Add(((SendMessageCommand)args[1]!).ParentMessageId);
                if (SendKeys.Count == 1) throw new IOException("fixed synthetic send failure");
                var id = Guid.NewGuid();
                return Task.FromResult(new CommandResult<SendMessageResult>
                {
                    RequestId = "fixture", CommandId = Guid.NewGuid(), Data = new SendMessageResult
                    { MessageId = id, ThreadId = id, CreatedAt = DateTimeOffset.UtcNow }
                });
            });
            var admin = ServiceProxy.Make<IAdminService>((method, args) =>
            {
                if (method.Name == "GetMessageThoughtSummariesAsync") return Task.FromResult(new MessageThoughtSummariesResult { Items = [] });
                if (method.Name == "UpdateProjectAsync") return UpdateProjectAsync((Guid)args![0]!, (UpdateProjectCommand)args[1]!);
                if (method.Name == "RequestReceiverSessionAsync")
                {
                    var command = (RequestReceiverSessionCommand)args![1]!;
                    SessionRequests.Add(command);
                    var data = Data.Single(item => item.Project.ProjectId == (Guid)args[0]!);
                    lock (data.Sync)
                    {
                        var next = data.Member.Workspace! with { Generation = data.Member.Workspace.Generation + 1,
                            RequestId = Guid.NewGuid(), State = "pending", Applied = null };
                        data.Member = data.Member with { Workspace = next };
                        data.Interaction = data.Interaction! with { ApprovalSessionState = "ended" };
                        return Task.FromResult(new CommandResult<ReceiverWorkspaceView>
                            { RequestId = "fixture", CommandId = Guid.NewGuid(), Data = next });
                    }
                }
                throw new NotSupportedException(method.Name);
            });
            Shell = new MainWindowViewModel(new Info(), query, commands, admin, Streams, new AvatarStore(Path.GetTempPath()),
                entries: entries) { UiState = uiState };
            Shell.GetType().GetField("dispatcher", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(Shell, Dispatcher.CurrentDispatcher);
            var groups = (IList)Field(Shell, "serviceGroups")!;
            for (var index = 0; index < 6; index++)
            {
                var data = existingData?[index] ?? new ProjectData(index);
                if (direct && index == 0) data.Project = data.Project with { ConversationKind = ConversationKinds.Direct, DirectAgentId = data.Member.AgentId };
                Data.Add(data); Streams.Data[data.Project.ProjectId] = data;
                var group = (GroupViewModel)Invoke(Shell, "CreateServiceGroup", data.Project)!;
                groups.Add(group); Groups.Add(group);
                if (existingData is null)
                    for (var message = 0; message < 3; message++) AddMessage(index);
            }
        }
        private async Task<CommandResult<ProjectView>> UpdateProjectAsync(Guid projectId, UpdateProjectCommand command)
        {
            ProjectUpdates.Add(command);
            await Task.Yield();
            var data = Data.Single(item => item.Project.ProjectId == projectId);
            lock (data.Sync)
            {
                if (command.ExpectedVersion != data.Project.Version)
                    throw new HarnessHub.Contracts.Errors.HarnessHubBusinessException(HarnessHub.Contracts.Errors.BusinessErrorCodes.VersionConflict, "Fixed project conflict");
                data.Project = data.Project with { Name = command.Name ?? data.Project.Name,
                    NotifyUnmentionedMembers = command.NotifyUnmentionedMembers ?? data.Project.NotifyUnmentionedMembers,
                    Version = data.Project.Version + 1 };
                return new CommandResult<ProjectView> { RequestId = "fixture", CommandId = Guid.NewGuid(), Data = data.Project };
            }
        }
        public void AddMessage(int index)
        {
            var data = Data[index];
            lock (data.Sync)
            {
                var id = Guid.NewGuid();
                data.Messages.Add(new MessageView
                {
                    MessageId = id, ProjectId = data.Project.ProjectId, ThreadId = id, AuthorPrincipalId = "fixture-agent",
                    AuthorAgentId = data.Member.AgentId, AuthorName = data.MemberName, Kind = "text", Body = "fixed synthetic message",
                    Mentions = [], CreatedAt = data.Project.CreatedAt.AddSeconds(data.Messages.Count + 1)
                });
                AddEvent(index, "message.created", id);
            }
        }
        public void AddApproval(int index)
        {
            var data = Data[index];
            var context = new InteractionReceiverContext { ReceiverInstanceId = Guid.NewGuid(), SessionGeneration = 4,
                SessionRequestId = Guid.NewGuid(), NativeSessionRef = "fixed-native-thread" };
            lock (data.Sync)
            {
                data.Member = data.Member with { MembershipId = Guid.NewGuid(), ParticipationConnectorId = Guid.NewGuid(),
                    Workspace = new ReceiverWorkspaceView { Generation = context.SessionGeneration, RequestId = context.SessionRequestId,
                        HistoryAfterEventSeq = 0, State = "ready", Applied = new ReceiverWorkspaceReport
                        { Generation = context.SessionGeneration, RequestId = context.SessionRequestId, State = "ready" } } };
                var id = Guid.NewGuid();
                data.Interaction = new InteractionView
                {
                    InteractionId = Guid.NewGuid(), MessageId = id, ProjectId = data.Project.ProjectId,
                    RequesterAgentId = data.Member.AgentId, RequesterConnectorId = data.Member.ParticipationConnectorId.Value,
                    Kind = InteractionKinds.ToolApproval, Title = "Fixed synthetic scoped approval", Options = [], AllowText = false,
                    State = InteractionStates.Answered, Version = 2, CreatedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(10),
                    ReceiverContext = context, ApprovalSessionState = "current", ApprovalOptions = [new InteractionApprovalOption
                    { OptionId = "native-session", Label = "Fixed native session scope", Description = "Fixed native cache scope", Scope = "native_session", Fingerprint = "fixed-option" }],
                    Response = new InteractionResponseView { Decision = InteractionDecisions.Approve, ApprovalOptionId = "native-session",
                        OptionIds = [], AnsweredBy = "local_user", AnsweredAt = DateTimeOffset.UtcNow }, DeliveryState = InteractionDeliveryStates.Applied
                };
                data.Messages.Add(new MessageView { MessageId = id, ProjectId = data.Project.ProjectId, ThreadId = id, AuthorPrincipalId = "fixture-agent",
                    AuthorAgentId = data.Member.AgentId, AuthorName = data.MemberName, Kind = "interaction", InteractionId = data.Interaction.InteractionId,
                    Body = "Fixed synthetic approval card", Mentions = [], CreatedAt = data.Project.CreatedAt.AddSeconds(data.Messages.Count + 1) });
                AddEvent(index, "message.created", id);
            }
        }
        public void AddEvent(int index, string type, Guid entity, JsonElement? payload = null)
        {
            var data = Data[index];
            lock (data.Sync) data.Events.Add(new ProjectEventView
            {
                Seq = data.Events.Count + 1, EventId = Guid.NewGuid(), ProjectId = data.Project.ProjectId,
                Type = type, EntityId = entity, CreatedAt = DateTimeOffset.UtcNow,
                Payload = payload ?? JsonSerializer.SerializeToElement(new { author_agent_id = data.Member.AgentId, task_id = data.Task.TaskId })
            });
        }
        private object Query(string method, object?[]? args)
        {
            if (QueryOverride?.Invoke(method, args) is { } overridden) return overridden;
            if (method == "GetProjectsAsync") return ProjectsAsync();
            if (method == "GetUsageAsync") { Interlocked.Increment(ref UsageReads); throw new InvalidOperationException("Overview must not query the task ledger."); }
            var data = Data.Single(data => data.Project.ProjectId == (Guid)args![0]!);
            return method switch
            {
                "GetSnapshotAsync" => SnapshotAsync(data, (CancellationToken)args![1]!),
                "GetMessageAsync" => MessageByIdAsync(data, (Guid)args![1]!, (CancellationToken)args[2]!),
                "GetMessagesByIdsAsync" => MessagesByIdsAsync(data, (IReadOnlyList<Guid>)args![1]!, (CancellationToken)args[2]!),
                "GetMessagesAsync" => MessagesAsync(data, (string?)args![1], (CancellationToken)args[3]!),
                "GetTimelineMessagesAsync" => MessagesAsync(data, (string?)args![2], (CancellationToken)args[3]!),
                "GetMembersAsync" => Task.FromResult(new MembersResult { Members = [data.Member] }),
                "GetInteractionAsync" => InteractionAsync(data),
                "GetTaskAsync" => Task.FromResult(new TaskDetailView
                {
                    Task = data.Task, Description = "fixed detail " + data.DetailNumber, Acceptance = [], RequiredChecks = [], Dependencies = [],
                    Children = [], Runs = [], Artifacts = [], Reviews = [], Waits = [], Handoffs = []
                }),
                _ => throw new NotSupportedException(method)
            };
        }
        private static Task<InteractionView> InteractionAsync(ProjectData data)
        {
            Interlocked.Increment(ref data.InteractionReads);
            lock (data.Sync) return Task.FromResult(data.Interaction!);
        }
        private async Task<ProjectsResult> ProjectsAsync()
        {
            Interlocked.Increment(ref ProjectListReads);
            if (BlockProjects is { } block) await block.Task;
            return new ProjectsResult { Projects = Data.Select(data => data.Project).ToArray() };
        }
        private static async Task<ProjectSnapshotView> SnapshotAsync(ProjectData data, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref data.SnapshotReads);
            if (data.BlockSnapshot is { } block) await block.Task.WaitAsync(cancellationToken);
            if (data.FailSnapshot) throw new IOException("fixed synthetic snapshot failure");
            lock (data.Sync) return new ProjectSnapshotView
            {
                Project = data.Project, Members = [data.Member with { Name = data.MemberName }], RecentMessages = [], Tasks = [data.Task],
                ActiveRuns = [], EventCursor = data.Events.Count, GeneratedAt = DateTimeOffset.UtcNow,
                Usage = new UsageSummaryView
                {
                    InputTokens = Unknown(), OutputTokens = Unknown(), TotalTokens = Unknown(), CostByCurrency = [], Scope = "project"
                }
            };
        }
        private static UsageMetricSummary Unknown() => new() { Quality = "unknown", Completeness = "partial" };
        private static async Task<MessageView> MessageByIdAsync(ProjectData data, Guid messageId, CancellationToken cancellationToken)
        {
            if (data.BlockMessages is { } block)
            {
                Interlocked.Increment(ref data.BlockedMessageReads);
                await block.Task.WaitAsync(cancellationToken);
            }
            if (data.FailMessages) throw new IOException("fixed synthetic message lookup failure");
            lock (data.Sync) return data.Messages.Single(message => message.MessageId == messageId);
        }
        private static async Task<PageResult<MessageView>> MessagesByIdsAsync(ProjectData data, IReadOnlyList<Guid> ids, CancellationToken cancellationToken)
        {
            if (data.BlockMessages is { } block)
            {
                Interlocked.Increment(ref data.BlockedMessageReads);
                await block.Task.WaitAsync(cancellationToken);
            }
            if (data.FailMessages) throw new IOException("fixed synthetic batch lookup failure");
            var set = ids.ToHashSet();
            lock (data.Sync) return new PageResult<MessageView> { Items = data.Messages.Where(m => set.Contains(m.MessageId)).ToArray() };
        }
        private static async Task<PageResult<MessageView>> MessagesAsync(ProjectData data, string? before, CancellationToken cancellationToken)
        {
            if (data.BlockMessages is { } block)
            {
                Interlocked.Increment(ref data.BlockedMessageReads);
                await block.Task.WaitAsync(cancellationToken);
            }
            if (data.FailMessages) throw new IOException("fixed synthetic page failure");
            lock (data.Sync)
            {
                var end = before is null ? data.Messages.Count : int.Parse(before, System.Globalization.CultureInfo.InvariantCulture);
                var start = Math.Max(0, end - 2);
                return new PageResult<MessageView> { Items = data.Messages.Skip(start).Take(end - start).ToArray(), NextCursor = start > 0 ? start.ToString(System.Globalization.CultureInfo.InvariantCulture) : null };
            }
        }
        public void Dispose() => Shell.Shutdown();
    }
    public sealed class ProjectData
    {
        public object Sync { get; } = new();
        public ProjectView Project { get; set; }
        public MemberView Member { get; set; }
        public InteractionView? Interaction;
        public int InteractionReads;
        public TaskSummaryView Task { get; }
        public string MemberName = "fixed friend";
        public int DetailNumber = 1;
        public int SnapshotReads;
        public int BlockedMessageReads;
        public bool FailSnapshot;
        public bool FailMessages;
        public bool FailEventRead;
        public long? HoldAfter;
        public TaskCompletionSource? BlockSnapshot;
        public TaskCompletionSource? BlockMessages;
        public List<MessageView> Messages { get; } = [];
        public List<ProjectEventView> Events { get; } = [];
        public ProjectData(int index)
        {
            Project = new ProjectView { ProjectId = Guid.NewGuid(), TeamId = Guid.NewGuid(), Name = "fixed group " + index,
                DispatchPaused = false, Version = 1, CreatedAt = DateTimeOffset.UtcNow.AddHours(-1) };
            Member = new MemberView { AgentId = Guid.NewGuid(), Name = MemberName, Role = "developer", Responsibilities = "",
                Permissions = [], Archived = false, Version = 1, ActiveRunCount = 0,
                LifetimeCost = new AgentLifetimeCostView { UpdatedAt = DateTimeOffset.UtcNow, Estimate = new ReceiverCostEstimate
                    { Amounts = [new ReceiverCostAmount { Currency = "USD", Amount = "0.1" }],
                        Quality = "estimated", Completeness = "partial", Source = "receiver.configured_prices" } } };
            var taskId = Guid.NewGuid();
            Task = new TaskSummaryView { TaskId = taskId, RootTaskId = taskId, ProjectId = Project.ProjectId,
                Title = "fixed task", State = "ready", Version = 1, CreatedAt = Project.CreatedAt };
        }
    }
    private sealed class Info : IApplicationInfoQuery
    { public ApplicationInfo GetApplicationInfo() => new("Conversation lifecycle fixture", "1.0"); }
    public sealed class StreamFixture : IEventStreamService
    {
        public ConcurrentDictionary<Guid, ProjectData> Data { get; } = new();
        private readonly ConcurrentDictionary<Guid, int> active = new();
        private readonly ConcurrentDictionary<Guid, int> starts = new();
        public int CleanupDelay { get; set; }
        public int TotalActive => active.Values.Sum();
        public int Active(Guid id) => active.GetValueOrDefault(id);
        public int Starts(Guid id) => starts.GetValueOrDefault(id);
        public async IAsyncEnumerable<ProjectEventView> ReadAsync(Guid projectId, long after, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            active.AddOrUpdate(projectId, 1, (_, count) => count + 1);
            starts.AddOrUpdate(projectId, 1, (_, count) => count + 1);
            try
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    ProjectEventView[] events;
                    var data = Data[projectId];
                    lock (data.Sync)
                    {
                        if (data.FailEventRead)
                        {
                            data.FailEventRead = false;
                            throw new IOException("fixed synthetic stream disconnect");
                        }
                        events = data.Events.Where(item => item.Seq > after && (data.HoldAfter is null || item.Seq <= data.HoldAfter)).ToArray();
                    }
                    foreach (var item in events) { cancellationToken.ThrowIfCancellationRequested(); after = item.Seq; yield return item; }
                    await Task.Delay(10, cancellationToken);
                }
            }
            finally
            {
                active.AddOrUpdate(projectId, 0, (_, count) => count - 1);
                if (CleanupDelay > 0) await Task.Delay(CleanupDelay);
            }
        }
    }
}

public class ServiceProxy : DispatchProxy
{
    public Func<MethodInfo, object?[]?, object?> Handler { get; set; } = null!;
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => Handler(targetMethod!, args);
    public static T Make<T>(Func<MethodInfo, object?[]?, object?> handler) where T : class
    {
        var proxy = Create<T, ServiceProxy>(); ((ServiceProxy)(object)proxy).Handler = handler; return proxy;
    }
}
