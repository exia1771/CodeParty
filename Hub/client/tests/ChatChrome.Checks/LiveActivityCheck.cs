using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.Data;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Contracts.Receivers;

internal static class LiveActivityCheck
{
    internal static int Run(bool withMembers)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        var frame = new DispatcherFrame();
        var run = CheckAsync(withMembers);
        _ = run.ContinueWith(_ => frame.Continue = false, TaskScheduler.FromCurrentSynchronizationContext());
        Dispatcher.PushFrame(frame);
        return run.GetAwaiter().GetResult();
    }

    private static async Task<int> CheckAsync(bool withMembers)
    {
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
            null, $"Synthetic history message {index}", now.AddSeconds(index - 1000)) { MessageId = Guid.NewGuid() }).ToArray();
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

        var live = friends.Select((member, index) =>
        {
            var attr = MakeAttribution(360 + index, roots[roots.Length - friends.Length + index].MessageId!.Value);
            member.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
            {
                Status = ReceiverStatuses.Live, Session = ReceiverSessionStates.Ready, Activity = ReceiverActivities.Responding,
                ActiveTurn = new ReceiverActiveTurn { ExecutionId = Guid.NewGuid(), ActionId = attr.ActionId, StartedAt = now },
                ReportedAt = now, ExpiresAt = now.AddMinutes(5)
            }, true, now));
            return attr;
        }).ToArray();
        group.Thinking.Update(friends);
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
        var window = new Window
        {
            Width = 1020, Height = 760, Content = view, ShowActivated = false, ShowInTaskbar = false,
            Title = "Synthetic multi-friend input latency"
        };
        window.Show();
        try
        {
            await Task.Delay(1000);
            var composer = (TextBox)view.FindName("Composer");
            composer.Focus();
            composer.Text = "Synthetic draft ";
            var inputDelays = new List<double>();
            var applyTimes = new List<double>();
            var memberTimes = new List<double>();
            var renderTimes = new List<double>();
            var allocations = new List<double>();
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
                        }, DispatcherPriority.Input);
                        if (withMembers)
                        {
                            using var batch = group.BeginMemberUpdate();
                            for (var i = 0; i < friends.Length; i++)
                                friends[i].UpdateReceiver(reports[i]);
                            group.Thinking.Update(friends);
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
                    if (sample == 5) renderTimes.Clear();
                }
            }

            var bubbles = group.ChatItems.OfType<FriendActivityBubbleViewModel>().ToArray();
            if (group.DefaultTurnAnchorResolver.GetSnapshots(group).Count != history.Length
                || bubbles.Any(b => b.IsHistoricalSnapshot)
                || bubbles.Where(b => !b.IsHistoricalSnapshot).Any(b => b.AttributedTimelineActivities.Single().Sequence <= 45 * friends.Length))
                throw new InvalidOperationException("Historical or live activity state is stale.");
            if (composer.Text != "Synthetic draft " + new string('x', 45)
                || group.ChatItems.OfType<FriendActivityBubbleViewModel>().Count(bubble => !bubble.IsHistoricalSnapshot) != friends.Length)
                throw new InvalidOperationException("The draft or the active turn count was not preserved.");
            double P95(List<double> values) => values.Order().ElementAt((int)Math.Ceiling(values.Count * .95) - 1);
            Console.WriteLine($"members={withMembers} member_p95_ms={P95(memberTimes):F2} render_ops={renderTimes.Count} render_p95_ms={P95(renderTimes.DefaultIfEmpty().ToList()):F2} "
                + $"alloc_kib={allocations.Average():F1} friends={friends.Length} messages={roots.Length} snapshots={history.Length} samples={inputDelays.Count} "
                + $"input_p95_ms={P95(inputDelays):F2} input_max_ms={inputDelays.Max():F2} "
                + $"activity_p95_ms={P95(applyTimes):F2} activity_max_ms={applyTimes.Max():F2}");
            int liveEvents = 0, historyEvents = 0;
            foreach (var bubble in bubbles)
                bubble.PropertyChanged += (_, _) => { if (bubble.IsHistoricalSnapshot) historyEvents++; else liveEvents++; };
            feed.ApplyPage(new(projectId, Guid.Empty, toolRows.Select((r, i) => r with
                { Sequence = 46 * toolRows.Length + i + 1 }).ToArray(), false, 47 * toolRows.Length));
            Console.WriteLine($"page_live_events={liveEvents} page_history_events={historyEvents}");
            if (liveEvents != friends.Length || historyEvents != 0)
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
            liveEvents = historyEvents = 0;
            feed.ApplyPage(new(projectId, Guid.Empty, [latest, latest with { Sequence = 999, Summary = "Older" }], false, 1000));
            var replaced = feed.Items.Single(r => r.View.ActivityId == latest.ActivityId);
            if (!replaced.IsExpanded || replaced.FirstSequence != oldSequence || first.AttributedTimelineActivities.Single() != latest
                || flyout.DisplayItems.Single().Title != latest.Summary || liveEvents != 1 || historyEvents != 0)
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
}
