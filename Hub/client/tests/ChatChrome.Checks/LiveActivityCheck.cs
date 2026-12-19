using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Data;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Background;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.ViewModels.Overview.Work;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Telemetry;

internal static class LiveActivityCheck
{
    internal static int Run(string[] args)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        var frame = new DispatcherFrame();
        var run = CheckAsync(args);
        _ = run.ContinueWith(_ => frame.Continue = false, TaskScheduler.FromCurrentSynchronizationContext());
        Dispatcher.PushFrame(frame);
        return run.GetAwaiter().GetResult();
    }

    private static async Task<int> CheckAsync(string[] args)
    {
        var wheel = args.Contains("--wheel");
        var continuous = args.Contains("--continuous");
        var scroll = args.Contains("--scroll") || wheel || continuous;
        var withMembers = args.Contains("--with-members") || scroll;
        var compareActive = args.Contains("--compare-active");
        var friends = Enumerable.Range(1, 12)
            .Select(index => WorkPanelChecks.Friend($"Synthetic friend {index}", Colors.Teal, Colors.SteelBlue))
            .ToArray();
        var group = new GroupViewModel("Synthetic activity pressure", "", [Colors.Teal], friends, new Channel())
        {
            ProjectId = Guid.NewGuid()
        };
        var projectId = group.ProjectId.Value;
        var now = DateTimeOffset.UtcNow;
        var roots = Enumerable.Range(0, 720).Select(index => new MessageItemViewModel(
            scroll && index % 3 != 0 ? friends[index % friends.Length] : null,
            $"Synthetic history message {index}", now.AddSeconds(index - 1000)) { MessageId = Guid.NewGuid() }).ToArray();
        foreach (var root in roots)
            group.Append(root);

        ActivityTurnAttribution MakeAttribution(int index, Guid rootId)
        {
            var member = friends[index % friends.Length];
            return new ActivityTurnAttribution(member.MembershipId!.Value, member.AgentId!.Value,
                $"synthetic-{index}", Guid.NewGuid(), rootId, rootId);
        }

        var history = Enumerable.Range(0, 360).Select(index => new ChatActivitySnapshotView
        {
            Attribution = MakeAttribution(index, roots[index].MessageId!.Value),
            Sequence = index + 1,
            FirstStartedAt = roots[index].CreatedAt,
            ObservedAt = roots[index].CreatedAt.AddSeconds(1)
        }).ToArray();
        group.DefaultTurnAnchorResolver.ApplySnapshotPage(new(projectId, Guid.Empty, history, false, history.Length));

        var live = friends.Select((_, index) =>
            MakeAttribution(360 + index, roots[roots.Length - friends.Length + index].MessageId!.Value)).ToArray();
        void Activate(int count)
        {
            using var batch = group.BeginMemberUpdate();
            for (var i = 0; i < count; i++)
            {
                friends[i].UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
                {
                    Status = ReceiverStatuses.Live, Session = ReceiverSessionStates.Ready, Activity = ReceiverActivities.Responding,
                    ActiveTurn = new ReceiverActiveTurn { ExecutionId = Guid.NewGuid(), ActionId = live[i].ActionId, StartedAt = now },
                    ReportedAt = now, ExpiresAt = now.AddMinutes(5)
                }, true, now));
            }
            group.Thinking.Update(friends);
        }
        if (!compareActive) Activate(friends.Length);
        group.DefaultTurnAnchorResolver.ApplyPage(new ActivityAttributionPage(projectId, Guid.Empty, live, [], [], []));
        var toolRows = live.Select((attr, index) => new TimelineActivityView
        {
            Sequence = index + 1, ActivityId = $"synthetic-tool-{index}", AgentId = attr.AgentId,
            MembershipId = attr.MembershipId, BranchId = Guid.Empty, SessionKey = "synthetic",
            Kind = "tool", Subtype = "edit", Summary = "Synthetic tool progress", Status = "observed",
            StartedAt = now, ObservedAt = now, TimeSource = "receiver_observed"
        }).ToArray();
        group.DefaultTurnAnchorResolver.ApplyPage(new ActivityAttributionPage(projectId, Guid.Empty, [], [],
            toolRows.Zip(live, (row, attr) => new ActivityItemAttribution(row.ActivityId, attr)).ToArray(), []));
        using var feed = new TimelineActivitiesViewModel(new ServiceGateway(() => null, null), projectId, () => Guid.Empty);
        group.SetTimelineActivities(feed);
        feed.ApplyPage(new(projectId, Guid.Empty, toolRows, false, toolRows.Length));

        var view = new ChatView { DataContext = new ChatFixture(group) };
        var panel = new ActivityOverflowView { Host = (IChatHost)view.DataContext, Width = 400, FillsHost = true };
        view.MemberPanel = panel;
        var layoutHost = new DockPanel();
        DockPanel.SetDock(panel, Dock.Right);
        layoutHost.Children.Add(panel);
        layoutHost.Children.Add(view);
        var window = new Window
        {
            Width = scroll ? 1240 : 1020, Height = 760, Content = layoutHost, ShowActivated = false, ShowInTaskbar = false,
            Title = "Synthetic multi-friend input latency"
        };
        window.Show();
        try
        {
            var historyHost = (ChatHistoryHost)view.FindName("MessageHistory");
            ChatSwitchCoverChecks.WaitReady(historyHost);
            var composer = (TextBox)view.FindName("Composer");
            composer.Focus();
            composer.Text = "Synthetic draft ";
            if (compareActive)
            {
                // Same window, history, roster and number of background pages at each load.
                var repeatedRefresh = false;
                foreach (var count in new[] { 1, 3, 12 })
                {
                    Activate(count);
                    var tasks = live.Take(count).Select((attr, i) => new BackgroundTaskView
                    {
                        AgentId = attr.AgentId, AgentName = friends[i].Name, MembershipId = attr.MembershipId,
                        BranchId = Guid.Empty, SessionKey = "synthetic", ReceivedAt = now, Live = true,
                        Task = new ReceiverBackgroundTask
                        {
                            Id = $"job-{i}", Kind = ReceiverBackgroundTaskKinds.Subagent, Title = "Synthetic job",
                            Status = ReceiverWorkItemStatuses.Running, StartedAt = now, UpdatedAt = now
                        }
                    }).ToArray();
                    var owners = friends.Take(count).Select(m => new WorkOwner(m.AgentId!.Value, m.Name, m.Initial,
                        m.StartColor, m.EndColor, null, true)).ToArray();
                    var refreshes = 0;
                    var layouts = 0;
                    var scrolls = 0;
                    var delays = new List<double>();
                    void Refreshed(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
                    {
                        if (string.IsNullOrEmpty(args.PropertyName)) refreshes++;
                    }
                    void Layout(object? sender, EventArgs args) => layouts++;
                    void Scroll(object sender, ScrollChangedEventArgs args) => scrolls++;
                    var list = ((ChatHistoryHost)view.FindName("MessageHistory")).ActiveList!;
                    list.LayoutUpdated += Layout;
                    var handler = new ScrollChangedEventHandler(Scroll);
                    list.AddHandler(ScrollViewer.ScrollChangedEvent, handler);
                    var probe = group.ChatStream.ActiveBubbles.Single(b => b.ActionId == live[0].ActionId);
                    for (var sample = 0; sample <= 20; sample++)
                    {
                        var at = now.AddSeconds(sample);
                        var page = tasks.Select(task => task with { ReceivedAt = at, Task = task.Task with { UpdatedAt = at } }).ToArray();
                        var rows = page.Select((task, i) => BackgroundTaskRow.Create(task, owners[i], at)).ToArray();
                        var start = Stopwatch.GetTimestamp();
                        var input = composer.Dispatcher.InvokeAsync(() =>
                        {
                            if (sample > 0) delays.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                            composer.CaretIndex = composer.Text.Length;
                            composer.SelectedText = "x";
                        }, DispatcherPriority.Input);
                        if (sample > 0) probe.PropertyChanged += Refreshed;
                        group.Background.Apply(page, rows);
                        probe.PropertyChanged -= Refreshed;
                        await input;
                        await Dispatcher.Yield(DispatcherPriority.Background);
                        if (sample != 0) continue;
                        layouts = scrolls = 0;
                        var active = group.ChatStream.ActiveBubbles.Where(b => !b.IsHistoricalSnapshot).ToArray();
                        if (active.Length != count) throw new InvalidOperationException("Unexpected active friend count.");
                    }
                    list.LayoutUpdated -= Layout;
                    list.RemoveHandler(ScrollViewer.ScrollChangedEvent, handler);
                    Console.WriteLine($"active={count} pages={delays.Count} first_bubble_refreshes={refreshes} layouts={layouts} scroll_events={scrolls} input_p95_ms={P95(delays):F2}");
                    repeatedRefresh |= refreshes > delays.Count;
                    if (!group.ChatStream.ActiveBubbles.Contains(probe) || group.ChatItems.Contains(probe) || group.ChatStream.ActiveBubbles
                        .Count(b => b.BackgroundTasks.SingleOrDefault()?.Row.Source.Task.UpdatedAt == now.AddSeconds(20)) != count)
                        throw new InvalidOperationException("Lost activity bubble or stale job state.");
                }
                if (composer.Text != "Synthetic draft " + new string('x', 63)) throw new InvalidOperationException("Lost input.");
                if (repeatedRefresh) throw new InvalidOperationException("A background page refreshed the same bubble repeatedly.");
                return 0;
            }
            if (wheel || continuous)
            {
                var list = historyHost.ActiveList!;
                var outer = Program.Descendants<ScrollViewer>(list).First();
                var surface = Program.Descendants<VirtualizingPanel>(list).First();
                var trace = args.Contains("--frame-trace") ? new FrameTrace() : null;
                var quiet = args.Contains("--quiet");
                var batches = 0;
                void Tick(int sample)
                {
                    if (quiet && sample > 1) return;
                    batches++;
                    var start = Stopwatch.GetTimestamp();
                    var at = now.AddMilliseconds(sample * 100);
                    using (group.BeginMemberUpdate())
                    {
                        for (var i = 0; i < friends.Length; i++)
                        {
                            var member = friends[i];
                            member.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
                            {
                                Status = ReceiverStatuses.Live, Session = ReceiverSessionStates.Ready, Activity = ReceiverActivities.Responding,
                                ActiveTurn = member.Receiver.ActiveTurn, ReportedAt = at, ExpiresAt = at.AddMinutes(5),
                                Runtime = new ReceiverRuntime
                                {
                                    ObservedAt = at,
                                    Model = new RuntimeModel { Id = "synthetic", Basis = ModelBasis.Effective },
                                    Context = new ReceiverRuntimeContext
                                    {
                                        UsedTokens = new CounterValue { Value = 49_000 + 2000 * i + sample * 70, Quality = MetricQuality.Reported, Source = "synthetic" },
                                        WindowTokens = new WindowValue { Value = 100_000, Quality = MetricQuality.Reported },
                                        Basis = ContextBasis.ExactWindow
                                    }
                                }
                            }, true, at));
                            member.Update(Presence.Idle, "", []);
                        }
                        group.Thinking.Update(friends);
                        group.RefreshMemberSummary();
                    }
                    var applied = Stopwatch.GetTimestamp();
                    var updates = toolRows.Select((row, i) => row with
                    {
                        Sequence = sample * friends.Length + i + 1, ObservedAt = at, Summary = $"Tool update {sample}"
                    }).ToArray();
                    feed.ApplyPage(new(projectId, Guid.Empty, updates, false, updates[^1].Sequence));
                    trace?.Batches.Add((start, applied, Stopwatch.GetTimestamp()));
                }
                await MeasureMotion(outer, surface, Tick, wheel, trace);
                Console.WriteLine($"activity_batches={batches}");
                if (group.ChatStream.ActiveBubbles.Count != friends.Length || composer.Text != "Synthetic draft "
                    || group.ChatStream.ActiveBubbles.Any(b => b.AttributedTimelineActivities.Single().Sequence <= friends.Length))
                    throw new InvalidOperationException("Lost updates or draft while scrolling.");
                return 0;
            }
            var inputDelays = new List<double>();
            var applyTimes = new List<double>();
            var memberTimes = new List<double>();
            var renderTimes = new List<double>();
            var allocations = new List<double>();
            var viewer = scroll ? Program.Descendants<ScrollViewer>(historyHost.ActiveList!).First() : null;
            var scrollTimes = new List<double>();
            var frameGaps = new List<double>();
            long pendingScroll = 0;
            void OnScroll(object sender, ScrollChangedEventArgs args)
            {
                if (pendingScroll == 0 || !ReferenceEquals(args.OriginalSource, viewer) || args.VerticalChange == 0) return;
                scrollTimes.Add(Stopwatch.GetElapsedTime(pendingScroll).TotalMilliseconds);
                pendingScroll = 0;
            }
            var lastFrame = 0L;
            var renderTime = TimeSpan.MinValue;
            void OnFrame(object? sender, EventArgs args)
            {
                var time = ((RenderingEventArgs)args).RenderingTime;
                if (time == renderTime) return;
                renderTime = time;
                var stamp = Stopwatch.GetTimestamp();
                if (lastFrame != 0) frameGaps.Add(Stopwatch.GetElapsedTime(lastFrame, stamp).TotalMilliseconds);
                lastFrame = stamp;
            }
            // Render-priority Dispatcher callbacks include WPF work on this UI thread,
            // not GPU frame time. Keep the explicit layout probe outside the input samples.
            var hooks = composer.Dispatcher.Hooks;
            var renderOps = new Dictionary<DispatcherOperation, long>();
            void Started(object? sender, DispatcherHookEventArgs args)
            {
                if (args.Operation.Priority == DispatcherPriority.Render)
                    renderOps[args.Operation] = Stopwatch.GetTimestamp();
            }
            void Completed(object? sender, DispatcherHookEventArgs args)
            {
                if (renderOps.Remove(args.Operation, out var start))
                    renderTimes.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            }
            hooks.OperationStarted += Started;
            hooks.OperationCompleted += Completed;
            try
            {
                await MeasureInput();
            }
            finally
            {
                if (viewer is not null)
                {
                    CompositionTarget.Rendering -= OnFrame;
                    viewer.ScrollChanged -= OnScroll;
                }
                hooks.OperationStarted -= Started;
                hooks.OperationCompleted -= Completed;
            }

            async Task MeasureInput()
            {
                for (var sample = 1; sample <= 45; sample++)
                {
                    await Task.Delay(32);
                    var update = toolRows.Select((row, index) => row with
                    {
                        Sequence = sample * toolRows.Length + index + 1,
                        ObservedAt = now.AddMilliseconds(sample * 33),
                        Summary = $"Synthetic progress sample {sample}"
                    }).ToArray();
                    var reports = withMembers ? friends.Select(member => ReceiverStatusViewModel.From(new ReceiverStatusView
                    {
                        Status = ReceiverStatuses.Live, Session = ReceiverSessionStates.Ready, Activity = ReceiverActivities.Responding,
                        ActiveTurn = member.Receiver.ActiveTurn, ReportedAt = now.AddMilliseconds(sample * 33),
                        ExpiresAt = now.AddMinutes(5)
                    }, true, now)).ToArray() : [];
                    var input = await composer.Dispatcher.InvokeAsync(() =>
                    {
                        var bytes = GC.GetAllocatedBytesForCurrentThread();
                        var start = Stopwatch.GetTimestamp();
                        var operation = composer.Dispatcher.InvokeAsync(() =>
                        {
                            if (sample > 5)
                                inputDelays.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                            composer.CaretIndex = composer.Text.Length;
                            composer.SelectedText = "x";
                            if (viewer is not null)
                            {
                                // Time from enqueue (before the simultaneous status update)
                                // to the outer viewer reporting movement after layout.
                                if (sample > 5) pendingScroll = start;
                                var direction = sample <= 30 ? -1 : 1;
                                viewer.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, -120 * direction)
                                    { RoutedEvent = UIElement.PreviewMouseWheelEvent });
                                viewer.ScrollToVerticalOffset(viewer.VerticalOffset + 96 * direction);
                            }
                        }, DispatcherPriority.Input);
                        if (withMembers)
                        {
                            using var batch = group.BeginMemberUpdate();
                            for (var i = 0; i < friends.Length; i++)
                            {
                                friends[i].UpdateReceiver(reports[i]);
                                if (scroll) friends[i].Update(Presence.Idle, "", []);
                            }
                            group.Thinking.Update(friends);
                            if (scroll) group.RefreshMemberSummary();
                        }
                        var applied = Stopwatch.GetTimestamp();
                        feed.ApplyPage(new(projectId, Guid.Empty, update, false, update[^1].Sequence));
                        if (sample > 5)
                        {
                            applyTimes.Add(Stopwatch.GetElapsedTime(applied).TotalMilliseconds);
                            memberTimes.Add(Stopwatch.GetElapsedTime(start, applied).TotalMilliseconds);
                            allocations.Add((GC.GetAllocatedBytesForCurrentThread() - bytes) / 1024d);
                        }
                        return operation;
                    }, DispatcherPriority.Background);
                    await input;
                    if (viewer is not null)
                    {
                        await Dispatcher.Yield(DispatcherPriority.Background);
                        if (pendingScroll != 0)
                            throw new InvalidOperationException($"No scroll movement at sample {sample}.");
                        if (sample == 5)
                        {
                            viewer.ScrollChanged += OnScroll;
                            CompositionTarget.Rendering += OnFrame;
                        }
                    }
                    if (sample == 5) renderTimes.Clear();
                }
            }

            var bubbles = group.ChatStream.ActiveBubbles.ToArray();
            if (group.DefaultTurnAnchorResolver.GetSnapshots(group).Count != history.Length
                || bubbles.Any(b => b.IsHistoricalSnapshot)
                || bubbles.Where(b => !b.IsHistoricalSnapshot).Any(b => b.AttributedTimelineActivities.Single().Sequence <= 45 * friends.Length))
                throw new InvalidOperationException("Historical or live activity state is stale.");
            if (composer.Text != "Synthetic draft " + new string('x', 45)
                || group.ChatStream.ActiveBubbles.Count(bubble => !bubble.IsHistoricalSnapshot) != friends.Length)
                throw new InvalidOperationException($"Unexpected draft length {composer.Text.Length} or active count {bubbles.Count(b => !b.IsHistoricalSnapshot)}.");
            double P95(List<double> values) => values.Order().ElementAt((int)Math.Ceiling(values.Count * .95) - 1);
            if (scroll)
                Console.WriteLine($"scroll_steps={scrollTimes.Count} scroll_p95_ms={P95(scrollTimes):F2} scroll_avg_ms={scrollTimes.Average():F2} " +
                    $"frame_gaps={frameGaps.Count} frame_p95_ms={P95(frameGaps):F2} frame_max_ms={frameGaps.Max():F2} over_33ms={frameGaps.Count(g => g > 33.33)}");
            Console.WriteLine($"members={withMembers} member_p95_ms={P95(memberTimes):F2} render_ops={renderTimes.Count} render_p95_ms={P95(renderTimes.DefaultIfEmpty().ToList()):F2} "
                + $"alloc_kib={allocations.Average():F1} friends={friends.Length} messages={roots.Length} snapshots={history.Length} samples={inputDelays.Count} "
                + $"input_p95_ms={P95(inputDelays):F2} input_max_ms={inputDelays.Max():F2} "
                + $"activity_p95_ms={P95(applyTimes):F2} activity_max_ms={applyTimes.Max():F2}");
            int liveEvents = 0, historyEvents = 0, broadcasts = 0;
            foreach (var bubble in bubbles)
                bubble.PropertyChanged += (_, change) =>
                {
                    if (bubble.IsHistoricalSnapshot) historyEvents++;
                    else if (string.IsNullOrEmpty(change.PropertyName)) broadcasts++;
                    else if (change.PropertyName == nameof(FriendActivityBubbleViewModel.AttributedTimelineActivities)) liveEvents++;
                    else if (change.PropertyName != nameof(FriendActivityBubbleViewModel.EmptyBodyFallbackText)) broadcasts++;
                };
            feed.ApplyPage(new(projectId, Guid.Empty, toolRows.Select((r, i) => r with
                { Sequence = 46 * toolRows.Length + i + 1 }).ToArray(), false, 47 * toolRows.Length));
            Console.WriteLine($"page_live_events={liveEvents} page_history_events={historyEvents}");
            if (liveEvents != friends.Length || historyEvents != 0 || broadcasts != 0)
                throw new InvalidOperationException("Stable tool revisions must notify only the affected live bubbles.");
            var layout = new List<double>();
            for (var n = 47; n < 62; n++)
            {
                feed.ApplyPage(new(projectId, Guid.Empty, toolRows.Select((r, i) => r with
                    { Sequence = n * toolRows.Length + i + 1, Summary = $"Revision {n}" }).ToArray(), false, (n+1) * toolRows.Length));
                var start = Stopwatch.GetTimestamp();
                window.UpdateLayout();
                layout.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                await Dispatcher.Yield(DispatcherPriority.Background);
            }
            Console.WriteLine($"layout_p95_ms={P95(layout):F2} layout_avg_ms={layout.Average():F2}");

            var first = bubbles.Single(b => b.ActionId == live[0].ActionId);
            using var flyout = new ActivityFlyoutViewModel(group, friends[0], ActivityFlyoutMode.Activity, first);
            var latest = toolRows[0] with { Sequence = 1000, Summary = "Latest revision" };
            var row = feed.Items.Single(r => r.View.ActivityId == latest.ActivityId);
            row.IsExpanded = true;
            var oldSequence = row.FirstSequence;
            liveEvents = historyEvents = broadcasts = 0;
            feed.ApplyPage(new(projectId, Guid.Empty, [latest, latest with { Sequence = 999, Summary = "Older" }], false, 1000));
            var replaced = feed.Items.Single(r => r.View.ActivityId == latest.ActivityId);
            if (!replaced.IsExpanded || replaced.FirstSequence != oldSequence || first.AttributedTimelineActivities.Single() != latest
                || flyout.DisplayItems.Single().Title != latest.Summary || liveEvents != 1 || historyEvents != 0 || broadcasts != 0)
                throw new InvalidOperationException("A same-page revision lost expansion, order, or live flyout content.");

            var extra = latest with { ActivityId = "extra-tool", Sequence = 1001 };
            group.DefaultTurnAnchorResolver.ApplyPage(new ActivityAttributionPage(projectId, Guid.Empty, [], [],
                [new ActivityItemAttribution(extra.ActivityId, live[0])], []));
            feed.ApplyPage(new(projectId, Guid.Empty, [extra], false, 1001));
            if (first.RealToolCount != 2 || flyout.TotalItemCount != 2)
                throw new InvalidOperationException("A new tool did not refresh the round and open flyout.");
            feed.Reset();
            if (first.RealToolCount != 0 || flyout.TotalItemCount != 0)
                throw new InvalidOperationException("Reset retained stale tool progress.");
            return 0;
        }
        finally
        {
            window.Close();
        }
    }

    private sealed class Channel : IMessageChannel
    {
        public Task<SendOutcome> SendAsync(MessageItemViewModel message) =>
            Task.FromResult(new SendOutcome(SendState.Received));
    }

    // Count only frames where a realized row actually changes screen position.
    // Offsets alone can change as the virtual panel revises its estimated extent.
    private static async Task MeasureMotion(ScrollViewer viewer, VirtualizingPanel panel, Action<int> tick, bool wheel, FrameTrace? trace)
    {
        const int warmupMs = 1000;
        var sampleMs = trace is null ? 4000 : 20_000;
        var times = new List<double>();
        var intervals = new List<double>();
        FrameworkElement? anchor = null;
        object? item = null;
        double y = 0, distance = 0, reverse = 0;
        var frameTime = TimeSpan.MinValue;
        long begin = 0, previous = 0;
        int inputs = 0, updates = 0, frames = 0;
        var clock = Stopwatch.StartNew();
        void Notch(int delta)
        {
            var preview = new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, delta) { RoutedEvent = UIElement.PreviewMouseWheelEvent };
            panel.RaiseEvent(preview);
            if (!preview.Handled)
                panel.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, delta) { RoutedEvent = UIElement.MouseWheelEvent });
        }
        void Frame(object? sender, EventArgs args)
        {
            var current = ((RenderingEventArgs)args).RenderingTime;
            if (current == frameTime) return;
            frameTime = current;
            var now = Stopwatch.GetTimestamp();
            trace?.Record(now);
            if (begin != 0)
            {
                frames++;
                if (previous != 0) intervals.Add(Stopwatch.GetElapsedTime(previous, now).TotalMilliseconds);
                previous = now;
                if (anchor is { IsVisible: true } && ReferenceEquals(anchor.DataContext, item) && viewer.IsAncestorOf(anchor))
                {
                    var next = anchor.TranslatePoint(default, viewer).Y;
                    if (Math.Abs(next - y) >= 0.5)
                    {
                        times.Add(Stopwatch.GetElapsedTime(begin, now).TotalMilliseconds);
                        distance += next - y;
                        if (next < y) reverse += y - next;
                        y = next;
                    }
                }
                else anchor = null;
                if (anchor is null || y > viewer.ViewportHeight * .75)
                {
                    for (int i = 0; i < VisualTreeHelper.GetChildrenCount(panel); i++)
                    {
                        if (VisualTreeHelper.GetChild(panel, i) is not FrameworkElement row || !row.IsVisible) continue;
                        var top = row.TranslatePoint(default, viewer).Y;
                        if (top + row.ActualHeight < 0 || top > viewer.ViewportHeight * .75) continue;
                        anchor = row;
                        item = row.DataContext;
                        y = top;
                        break;
                    }
                }
            }
            if (!wheel)
            {
                // Constant speed, independent of frame rate. Small steps stress row recycling.
                var target = clock.Elapsed.TotalMilliseconds * 1.2;
                var step = target - inputs;
                if (step >= 1)
                {
                    viewer.ScrollToVerticalOffset(viewer.VerticalOffset - Math.Floor(step));
                    inputs += (int)step;
                }
            }
        }

        if (!wheel)
            panel.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, 120) { RoutedEvent = UIElement.PreviewMouseWheelEvent });
        trace?.Attach(panel);
        CompositionTarget.Rendering += Frame;
        try
        {
            while (clock.ElapsedMilliseconds < warmupMs + sampleMs)
            {
                var elapsed = clock.ElapsedMilliseconds;
                if (begin == 0 && elapsed >= warmupMs) begin = Stopwatch.GetTimestamp();
                if (elapsed >= updates * 100) tick(++updates);
                if (wheel && elapsed >= inputs * 50)
                {
                    Notch(120);
                    inputs++;
                }
                var next = Math.Min(wheel ? inputs * 50 : int.MaxValue, updates * 100);
                await Task.Delay(Math.Max(1, next - (int)clock.ElapsedMilliseconds));
            }
        }
        finally
        {
            CompositionTarget.Rendering -= Frame;
            trace?.Detach(panel);
        }
        var end = Stopwatch.GetTimestamp();
        var seconds = Stopwatch.GetElapsedTime(begin, end).TotalSeconds;
        if (times.Count < 2 || distance <= 0 || updates < (sampleMs + warmupMs) / 100 - 2 || viewer.VerticalOffset <= 0)
            throw new InvalidOperationException($"Incomplete scroll: frames={frames}, moved={times.Count}, distance={distance:F1}, updates={updates}");
        var gaps = times.Zip(times.Skip(1), (a, b) => b - a).ToArray();
        double P95(IEnumerable<double> values) => values.Order().ElementAt((int)Math.Ceiling(values.Count() * .95) - 1);
        trace?.Print(begin);
        Console.WriteLine($"present_range={begin},{end}");
        Console.WriteLine($"wheel={wheel} reduced={Motion.IsReduced} tier={RenderCapability.Tier >> 16} inputs={inputs} seconds={seconds:F3} " +
            $"moving_fps={times.Count / seconds:F1} distance_dip={distance:F0} reverse_dip={reverse:F1} move_p95_ms={P95(gaps):F2} move_max_ms={gaps.Max():F2} " +
            $"render_fps={frames / seconds:F1} frame_p95_ms={P95(intervals):F2} over33={intervals.Count(ms => ms > 33.33)}");
    }

    // Preallocate the trace. Formatting and console output happen after sampling.
    private sealed class FrameTrace
    {
        private readonly List<(long At, long Pause, long Bytes, int Rows, int Layouts, long Longest, int Priority, long Wait, long Busy)> frames = new(8192);
        internal readonly List<(long Start, long Members, long End)> Batches = new(256);
        private long started, longest, lastCompleted, wait, busy;
        private DispatcherOperation? active;
        private int rows, layouts, priority;

        internal void Attach(VirtualizingPanel panel)
        {
            panel.LayoutUpdated += Layout;
            VirtualizingStackPanel.AddCleanUpVirtualizedItemHandler(ItemsControl.GetItemsOwner(panel), Rebind);
            panel.Dispatcher.Hooks.OperationStarted += Started;
            panel.Dispatcher.Hooks.OperationCompleted += Completed;
        }

        internal void Detach(VirtualizingPanel panel)
        {
            panel.LayoutUpdated -= Layout;
            VirtualizingStackPanel.RemoveCleanUpVirtualizedItemHandler(ItemsControl.GetItemsOwner(panel), Rebind);
            panel.Dispatcher.Hooks.OperationStarted -= Started;
            panel.Dispatcher.Hooks.OperationCompleted -= Completed;
        }

        private void Layout(object? sender, EventArgs args) => layouts++;
        private void Rebind(object sender, CleanUpVirtualizedItemEventArgs args) => rows++;
        private void Started(object? sender, DispatcherHookEventArgs args)
        {
            if (active is not null) return;
            active = args.Operation;
            started = Stopwatch.GetTimestamp();
            if (lastCompleted != 0) wait = Math.Max(wait, started - lastCompleted);
        }
        private void Completed(object? sender, DispatcherHookEventArgs args)
        {
            if (args.Operation != active) return;
            active = null;
            lastCompleted = Stopwatch.GetTimestamp();
            var elapsed = lastCompleted - started;
            busy += elapsed;
            if (elapsed <= longest) return;
            longest = elapsed;
            priority = (int)args.Operation.Priority;
        }
        internal void Record(long timestamp)
        {
            frames.Add((timestamp, GC.GetTotalPauseDuration().Ticks, GC.GetAllocatedBytesForCurrentThread(), rows, layouts, longest, priority, wait, busy));
            longest = wait = busy = 0;
            rows = layouts = 0;
        }
        internal void Print(long begin)
        {
            var sample = frames.Where(frame => frame.At >= begin).ToArray();
            var allocated = (sample[^1].Bytes - sample[0].Bytes) / (1024d * 1024);
            var pauses = TimeSpan.FromTicks(sample[^1].Pause - sample[0].Pause).TotalMilliseconds;
            Console.WriteLine($"cleanups={sample.Sum(frame => frame.Rows)} layouts={sample.Sum(frame => frame.Layouts)} ui_alloc_mib={allocated:F1} gc_pause_ms={pauses:F2}");
            Console.WriteLine($"frequency={Stopwatch.Frequency}");
            foreach (var (at, pause, bytes, realized, passes, elapsed, pri, idle, work) in frames)
                Console.WriteLine($"frame={at},{pause},{bytes},{realized},{passes},{elapsed},{pri},{idle},{work}");
            foreach (var (start, members, end) in Batches)
                Console.WriteLine($"batch={start},{members},{end}");
        }
    }
}
