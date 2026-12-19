using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.Data;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.Views;
using HarnessHub.Client.Views.Shell;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Telemetry;

internal static partial class ConversationBranchChecks
{
    internal sealed partial class BranchHub
    {
        public void SeedWorkers()
        {
            members.Clear();
            for (var i = 0; i < 12; i++)
            {
                var name = $"Synthetic {i:D2}";
                members.Add(Member(name, online: true));
                SetBaseActiveTurn(name, DateTimeOffset.UtcNow, $"synthetic-{i}");
            }
        }

        public void ReportWorkers(int sample)
        {
            var now = DateTimeOffset.UtcNow;
            lock (members)
            {
                for (var i = 0; i < members.Count; i++)
                {
                    var member = members[i];
                    members[i] = member with
                    {
                        Quota = new AgentQuotaView
                        {
                            Sources = [new ReceiverQuotaSourceView
                            {
                                ConnectorId = member.ParticipationConnectorId!.Value, Live = true, ReceivedAt = start,
                                Snapshot = new ReceiverQuotaSnapshot
                                {
                                    ObservedAt = start,
                                    Meters = [new ReceiverQuotaMeter
                                    {
                                        Id = "daily", Label = "Daily", Kind = "period", Unit = "percent",
                                        Remaining = "65", Quality = "reported"
                                    }]
                                }
                            }]
                        },
                        Receiver = member.Receiver! with
                        {
                            ReportedAt = now, ExpiresAt = now.AddMinutes(5),
                            Runtime = new ReceiverRuntime
                            {
                                ObservedAt = now,
                                Model = new RuntimeModel { Id = "synthetic", Basis = ModelBasis.Effective },
                                Context = new ReceiverRuntimeContext
                                {
                                    UsedTokens = new CounterValue { Value = 40_000 + i * 100 + sample, Quality = MetricQuality.Reported, Source = "synthetic" },
                                    WindowTokens = new WindowValue { Value = 100_000, Quality = MetricQuality.Reported },
                                    Basis = ContextBasis.ExactWindow
                                }
                            }
                        }
                    };
                }
            }
        }
    }

    private sealed class ShellInfo : IApplicationInfoQuery
    {
        public ApplicationInfo GetApplicationInfo() => new("Synthetic", ContractInfo.Version);
    }

    public static int RunShellRender(string[] args)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        var frame = new DispatcherFrame();
        var task = MeasureShell(args);
        _ = task.ContinueWith(_ => frame.Continue = false, TaskScheduler.FromCurrentSynchronizationContext());
        Dispatcher.PushFrame(frame);
        task.GetAwaiter().GetResult();
        return 0;
    }

    private static async Task MeasureShell(string[] args)
    {
        var dir = Directory.CreateTempSubdirectory("HubShellRender-");
        using var hub = new BranchHub();
        hub.SeedWorkers();
        hub.ReportWorkers(0);
        var group = new GroupViewModel("Synthetic", "", [Colors.Teal], [], new ProjectMessageChannel(hub.Gateway, hub.ProjectId))
            { ProjectId = hub.ProjectId };
        using var connection = new ProjectConnection(hub.Gateway, group, Dispatcher.CurrentDispatcher, _ => { });
        var model = new MainWindowViewModel(new ShellInfo(), hub.Queries, hub.Commands, hub.Admin, hub.Events, new AvatarStore(dir.FullName));
        var window = new MainWindow(model) { Width = 1200, Height = 760, ShowActivated = false, ShowInTaskbar = false };
        try
        {
            await model.InitializeAsync();
            await connection.StartAsync();
            model.Groups.Add(group);
            for (var i = 0; i < 36; i++)
                model.Groups.Add(new GroupViewModel($"Group {i:D2}", "", [Colors.Teal], [], new Channel()));
            typeof(MainWindowViewModel).GetField("teamFriends", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                .SetValue(model, group.Members);
            model.SelectedGroup = group;
            model.IsRailExpanded = true;
            model.Settings.IsReducedMotion = false;
            window.Show();
            await Task.Delay(600);
            model.IsFriendsSection = args.Contains("--friends");
            var detail = args.Contains("--details") ? new GroupDetailWindow(group, model, window)
                { ShowInTaskbar = false, Height = 390 } : null;
            detail?.Show();
            var rail = (FrameworkElement)window.FindName("Rail");
            var list = (ListBox)rail.FindName("RailList");
            var viewer = Program.Descendants<ScrollViewer>(list).First();
            await Task.Delay(350);
            Assert(viewer.IsVisible && viewer.ScrollableHeight > 500 && group.Members.Count == 12, "Rail or worker setup failed");
            var scroll = detail is null ? viewer : Program.Descendants<ScrollViewer>(detail).MaxBy(v => v.ScrollableHeight)!;
            Assert(scroll.ScrollableHeight > 250 && model.Friends.Count == 12 && model.SelectedGroup == group, "Missing scroll range or members.");
            Assert(((FrameworkElement)window.FindName("ChatView")).IsVisible != args.Contains("--friends"), "Unexpected main page.");
            await MeasureScroll(scroll, detail?.FindName("MemberList") as ItemsControl, group, connection, hub, args);
        }
        finally
        {
            if (window.IsVisible) window.Close();
            model.Shutdown();
            dir.Delete(recursive: true);
        }
    }

    private static async Task MeasureScroll(ScrollViewer viewer, ItemsControl? roster, GroupViewModel group, ProjectConnection connection, BranchHub hub, string[] args)
    {
        int count = args.Contains("--short") ? 20 : 75;
        const int warmup = 8, interval = 200;
        var frames = new List<long>(4096);
        var moving = new List<long>(4096);
        var refreshes = new List<double>(count);
        var input = new List<double>(count);
        int layouts = 0, commands = 0, events = 0, rebuilds = 0;
        var extent = Math.Min(viewer.ScrollableHeight, 1000);
        double offset = 0, travel = 0;
        long begin = 0, bytes = 0;
        var pause = TimeSpan.Zero;
        var clock = Stopwatch.StartNew();
        var last = TimeSpan.MinValue;
        void Step(object? sender, EventArgs args)
        {
            var time = ((RenderingEventArgs)args).RenderingTime;
            if (time == last) return;
            last = time;
            var now = Stopwatch.GetTimestamp();
            if (begin != 0)
            {
                frames.Add(now);
                var distance = Math.Abs(viewer.VerticalOffset - offset);
                if (distance >= .5) moving.Add(now);
                travel += distance;
            }
            offset = viewer.VerticalOffset;
            var t = clock.Elapsed.TotalMilliseconds % (2 * extent);
            viewer.ScrollToVerticalOffset(Math.Min(t, 2 * extent - t));
        }
        void Layout(object? sender, EventArgs args) => layouts++;
        void Requery(object? sender, EventArgs args) => commands++;
        void Changed(object? sender, System.ComponentModel.PropertyChangedEventArgs args) => events++;
        void RowsChanged(object sender, System.Windows.Controls.Primitives.ItemsChangedEventArgs args) => rebuilds++;
        if (roster is not null) roster.ItemContainerGenerator.ItemsChanged += RowsChanged;
        viewer.LayoutUpdated += Layout;
        CommandManager.RequerySuggested += Requery;
        CompositionTarget.Rendering += Step;
        group.PropertyChanged += Changed;
        foreach (var member in group.Members) member.PropertyChanged += Changed;
        try
        {
            for (int i = 0; i < warmup + count; i++)
            {
                if (i == warmup)
                {
                    commands = layouts = events = rebuilds = 0;
                    begin = Stopwatch.GetTimestamp();
                    bytes = GC.GetAllocatedBytesForCurrentThread();
                    pause = GC.GetTotalPauseDuration();
                }
                hub.ReportWorkers(i);
                var start = Stopwatch.GetTimestamp();
                await connection.RefreshAsync();
                var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                var delay = await viewer.Dispatcher.InvokeAsync(() => Stopwatch.GetElapsedTime(start).TotalMilliseconds, DispatcherPriority.Input);
                if (begin != 0)
                {
                    refreshes.Add(elapsed);
                    input.Add(delay);
                }
                await Task.Delay(Math.Max(1, (i + 1) * interval - (int)clock.ElapsedMilliseconds));
            }
        }
        finally
        {
            viewer.LayoutUpdated -= Layout;
            CommandManager.RequerySuggested -= Requery;
            CompositionTarget.Rendering -= Step;
            group.PropertyChanged -= Changed;
            if (roster is not null) roster.ItemContainerGenerator.ItemsChanged -= RowsChanged;
            foreach (var member in group.Members) member.PropertyChanged -= Changed;
        }
        var end = Stopwatch.GetTimestamp();
        var seconds = Stopwatch.GetElapsedTime(begin, end).TotalSeconds;
        var mib = (GC.GetAllocatedBytesForCurrentThread() - bytes) / 1048576d;
        var gc = (GC.GetTotalPauseDuration() - pause).TotalMilliseconds;
        var gaps = frames.Zip(frames.Skip(1), (a,b) => Stopwatch.GetElapsedTime(a,b).TotalMilliseconds).ToArray();
        double P95(IEnumerable<double> data) => data.Order().ElementAt((int)Math.Ceiling(data.Count() * .95) - 1);
        Console.WriteLine($"present_range={begin},{end}");
        Console.WriteLine($"detail={args.Contains("--details")} extent={extent:F0} roster_resets={rebuilds}");
        Console.WriteLine($"shell friends={args.Contains("--friends")} seconds={seconds:F2} workers={group.Members.Count} reports={count} layouts={layouts} events={events} requery={commands} alloc_mib={mib:F1} pause_ms={gc:F1} " +
            $"moving_fps={moving.Count/seconds:F1} dip={travel:F0} ui_fps={frames.Count/seconds:F1} p95_ms={P95(gaps):F2} max_ms={gaps.Max():F2} over25={gaps.Count(g => g > 25)} over33={gaps.Count(g => g > 1000d/30)} " +
            $"refresh_p95_ms={P95(refreshes):F2} input_p95_ms={P95(input):F2} input_max_ms={input.Max():F2}");
        Assert(travel > seconds * 500 && group.Members.All(m => m.Receiver.Runtime?.Context?.UsedTokens?.Value % 100 == count + warmup - 1),
            "Insufficient movement or stale worker reports.");
        if (roster is not null && args.Contains("--verify"))
        {
            Assert(rebuilds == 0 && roster.Items.Count == 12, "An unchanged roster regenerated its rows.");
            var moved = group.Members[^1];
            moved.Update(HarnessHub.Client.ViewModels.Members.Presence.Working, "Synthetic change", []);
            group.RefreshMemberSummary();
            await Dispatcher.Yield(DispatcherPriority.Background);
            Assert(ReferenceEquals(roster.Items[0], moved), "A newly busy member did not move to the front.");
            group.Members = group.Members.SkipLast(1).ToArray();
            await Dispatcher.Yield(DispatcherPriority.Background);
            Assert(roster.Items.Count == 11 && !roster.Items.Contains(moved), "The detail window retained a removed member.");
            Console.WriteLine("PASS: stable roster rows, presence reordering and removal");
        }
    }
}
