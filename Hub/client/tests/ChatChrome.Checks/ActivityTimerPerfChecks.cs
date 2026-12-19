using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.Data;
using HarnessHub.Client.Localization;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.Views;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Events;
using HarnessHub.Contracts.Interactions;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Telemetry;

internal static class ActivityTimerPerfChecks
{
    public static void Run(int repeat = 1)
    {
        repeat = Math.Max(1, repeat);
        for (var round = 1; round <= repeat; round++)
        {
            VerifyReceiverReports();
            VerifyRealTimerSteadyTicks(round);
            VerifyElapsedVisibilityTransitions(round);
            VerifyDependentVisibilityTransition();
            VerifyLayoutDetailEntriesAndConverter();
            VerifyDetailMemberRenameDuringStoppingAndTimers();
            VerifyLiveRegionLifecycleAndReload();
        }

        Console.WriteLine($"PASS: pure timer notifications targeted (0 empty broadcasts, 0 command refreshes), detail member rename updates title/header in Stopping state, layout/converter stable, and LiveRegion suppresses hidden history lists while keeping visible two-pass alerts ({repeat} round(s))");
    }

    private static void VerifyReceiverReports()
    {
        var friend = WorkPanelChecks.Friend("Heartbeat", Colors.Teal, Colors.SteelBlue);
        var group = new GroupViewModel("合成成员刷新", "", [Colors.Teal], [friend], new Channel());
        var now = DateTimeOffset.UtcNow;
        var turn = new ReceiverActiveTurn { ExecutionId = Guid.NewGuid(), ActionId = "first", StartedAt = now };
        void Report(ReceiverActiveTurn active, int seconds, int? used = null)
        {
            using var batch = group.BeginMemberUpdate();
            var at = now.AddSeconds(seconds);
            friend.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
            {
                Status = ReceiverStatuses.Live, Session = ReceiverSessionStates.Ready, Activity = ReceiverActivities.Responding,
                ActiveTurn = active, ReportedAt = at, ExpiresAt = at.AddMinutes(5),
                Runtime = used is null ? null : new ReceiverRuntime
                {
                    ObservedAt = at,
                    Context = new ReceiverRuntimeContext
                    {
                        UsedTokens = new CounterValue { Value = used.Value, Quality = MetricQuality.Reported, Source = "synthetic" },
                        WindowTokens = new WindowValue { Value = 100_000, Quality = MetricQuality.Reported },
                        Basis = ContextBasis.ExactWindow
                    }
                }
            }, true, at));
            friend.Update(Presence.Idle, "", []);
            group.Thinking.Update([friend]);
            group.RefreshMemberSummary();
        }

        var stream = group.ChatStream;
        Report(turn, 0);
        using var monitor = new BubbleMonitor(stream.ActiveBubbles.Single());
        var broadcasts = 0;
        friend.PropertyChanged += (_, args) => { if (string.IsNullOrEmpty(args.PropertyName)) broadcasts++; };
        Report(turn, 1);
        Assert(friend.Receiver.ReportedAt == now.AddSeconds(1) && friend.Receiver.ExpiresAt == now.AddMinutes(5).AddSeconds(1),
            "The latest receiver lease was lost.");
        Assert(broadcasts == 0 && monitor.EmptyBroadcasts == 0 && monitor.TotalCommandRefreshes == 0
            && ReferenceEquals(stream.ActiveBubbles.Single(), monitor.Bubble), "A heartbeat republished the member or live turn.");
        Report(turn, 2, 20_000);
        var card = friend.RuntimeCard;
        Report(turn, 3, 60_000);
        Assert(broadcasts == 0 && friend.HasChatRuntime && friend.ChatRuntime?.ContextRingValue == .6
            && monitor.Bubble.LiveContextRingValue == .6 && !ReferenceEquals(friend.RuntimeCard, card),
            "A runtime sample left stale context or republished the author.");
        Report(turn, 4);
        Assert(!friend.HasChatRuntime && !monitor.Bubble.HasLiveContext, "Missing runtime retained a live context ring.");
        Report(turn with { ExecutionId = Guid.NewGuid(), ActionId = "next" }, 5);
        Assert(stream.ActiveBubbles.Single().ActionId == "next", "A real turn change was suppressed.");
        group.Thinking.Reset();
    }

    private static void VerifyRealTimerSteadyTicks(int round)
    {
        var friends = new[]
        {
            WorkPanelChecks.Friend("TimerPerfA", Colors.Teal, Colors.SteelBlue),
            WorkPanelChecks.Friend("TimerPerfB", Colors.DarkSlateBlue, Colors.MediumPurple)
        };
        var projectId = Guid.NewGuid();
        var group = new GroupViewModel("纯计时回归", "", [Colors.Teal], friends, new Channel())
        {
            ProjectId = projectId
        };
        var now = DateTimeOffset.UtcNow;
        var seedMsg = new MessageItemViewModel(null, "合成上下文消息", now.AddMinutes(-2)) { MessageId = Guid.NewGuid() };
        group.AppendTimeline(seedMsg, seedMsg.CreatedAt);

        var attrs = friends.Select((m, idx) => new ActivityTurnAttribution(
            m.MembershipId!.Value,
            m.AgentId!.Value,
            $"timer-perf-{round}-{idx}",
            Guid.NewGuid(),
            seedMsg.MessageId!.Value,
            seedMsg.MessageId!.Value)).ToArray();

        using (group.BeginMemberUpdate())
        {
            for (var i = 0; i < friends.Length; i++)
            {
                var started = now.AddSeconds(-15 - i * 10);
                friends[i].UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
                {
                    Status = ReceiverStatuses.Live,
                    Session = ReceiverSessionStates.Ready,
                    Activity = ReceiverActivities.Responding,
                    ActiveTurn = new ReceiverActiveTurn
                    {
                        ExecutionId = Guid.NewGuid(),
                        ActionId = attrs[i].ActionId,
                        StartedAt = started,
                        NativeProgressAt = started
                    },
                    ReportedAt = now,
                    ExpiresAt = now.AddMinutes(10)
                }, true, now));
            }
            group.Thinking.Update(friends);
        }
        group.DefaultTurnAnchorResolver.ApplyPage(new ActivityAttributionPage(projectId, Guid.Empty, attrs, [], [], []));
        Flush(DispatcherPriority.ApplicationIdle);

        var bubbles = group.ChatStream.ActiveBubbles.Where(b => !b.IsHistoricalSnapshot).ToArray();
        Assert(bubbles.Length == 2, $"expected 2 live bubbles, got {bubbles.Length}");

        var monitors = bubbles.Select(b => new BubbleMonitor(b)).ToArray();
        var collectionChanges = 0;
        void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs args) => collectionChanges++;
        ((INotifyCollectionChanged)group.ChatItems).CollectionChanged += OnCollectionChanged;

        try
        {
            WaitUntil(() => monitors.All(m => m.ObservedElapsedTexts.Count >= 4), 7000, "3 real 1s timer ticks per live bubble");
            Flush(DispatcherPriority.DataBind);

            Assert(collectionChanges == 0, $"pure timer ticks mutated ChatItems {collectionChanges} time(s)");
            foreach (var mon in monitors)
            {
                var b = mon.Bubble;
                var p = mon.Probe;
                var transitions = mon.ObservedElapsedTexts.Count - 1;
                Assert(transitions >= 3, $"{b.AuthorName}: expected >=3 transitions, got {transitions}");
                Assert(p.ElapsedText == b.ElapsedText, $"{b.AuthorName}: bound ElapsedText '{p.ElapsedText}' != VM '{b.ElapsedText}'");
                Assert(p.HasElapsed == b.HasElapsed && p.HasProcessSummary == b.HasProcessSummary
                    && p.HasFooter == b.HasFooter && p.ShowInlineListAction == b.ShowInlineListAction
                    && p.HasBubbleSurface == b.HasBubbleSurface,
                    $"{b.AuthorName}: bound visibility diverged from VM after steady ticks");
                Assert(mon.EmptyBroadcasts == 0, $"{b.AuthorName}: triggered {mon.EmptyBroadcasts} full-property broadcast(s)");
                Assert(mon.TotalCommandRefreshes == 0, $"{b.AuthorName}: triggered {mon.TotalCommandRefreshes} command refresh(es)");
                Assert(mon.NamedPropertyCounts.GetValueOrDefault(nameof(FriendActivityBubbleViewModel.ProcessSummaryText)) == 0,
                    $"{b.AuthorName}: ProcessSummaryText notified on steady timer ticks");
                Assert(mon.NamedPropertyCounts.Count == 1 && mon.NamedPropertyCounts.ContainsKey(nameof(FriendActivityBubbleViewModel.ElapsedText)),
                    $"{b.AuthorName}: expected only ElapsedText notifications on steady ticks, got [{string.Join(", ", mon.NamedPropertyCounts.Keys)}]");
            }
        }
        finally
        {
            ((INotifyCollectionChanged)group.ChatItems).CollectionChanged -= OnCollectionChanged;
            foreach (var mon in monitors) mon.Dispose();
            group.Thinking.Reset();
            Flush(DispatcherPriority.ApplicationIdle);
        }
    }

    private static void VerifyElapsedVisibilityTransitions(int round)
    {
        var friend = WorkPanelChecks.Friend("TimerVisFriend", Colors.SeaGreen, Colors.OliveDrab);
        var projectId = Guid.NewGuid();
        var group = new GroupViewModel("纯计时显隐", "", [Colors.SeaGreen], [friend], new Channel()) { ProjectId = projectId };
        var now = DateTimeOffset.UtcNow;
        var seedMsg = new MessageItemViewModel(null, "合成显隐消息", now.AddMinutes(-1)) { MessageId = Guid.NewGuid() };
        group.AppendTimeline(seedMsg, seedMsg.CreatedAt);

        var attr = new ActivityTurnAttribution(friend.MembershipId!.Value, friend.AgentId!.Value,
            $"timer-vis-{round}", Guid.NewGuid(), seedMsg.MessageId!.Value, seedMsg.MessageId!.Value);

        using (group.BeginMemberUpdate())
        {
            friend.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
            {
                Status = ReceiverStatuses.Live,
                Session = ReceiverSessionStates.Ready,
                Activity = ReceiverActivities.Responding,
                ActiveTurn = new ReceiverActiveTurn
                {
                    ExecutionId = Guid.NewGuid(),
                    ActionId = attr.ActionId,
                    StartedAt = now,
                    NativeProgressAt = null
                },
                ReportedAt = now,
                ExpiresAt = now.AddMinutes(10)
            }, true, now));
            group.Thinking.Update([friend]);
        }
        group.DefaultTurnAnchorResolver.ApplyPage(new ActivityAttributionPage(projectId, Guid.Empty, [attr], [], [], []));
        Flush(DispatcherPriority.ApplicationIdle);
        group.Thinking.SetPaused(true);

        var bubble = group.ChatStream.ActiveBubbles.First(b => !b.IsHistoricalSnapshot);
        var row = group.Activity.AllRows.First(r => r.Member?.AgentId == friend.AgentId);

        using var mon = new BubbleMonitor(bubble);
        try
        {
            AssertSameInstant(mon, null, false);
            void TickElapsedOnly(string elapsed) => row.Set(row.Member, row.Name, row.StateText, row.IsRetrying,
                null, null, null, null, null, null, elapsed, row.Status);

            TickElapsedOnly("1.0s");
            Flush(DispatcherPriority.DataBind);
            AssertSameInstant(mon, "1.0s", true);

            TickElapsedOnly("2.0s");
            Flush(DispatcherPriority.DataBind);
            AssertSameInstant(mon, "2.0s", true);

            TickElapsedOnly(string.Empty);
            Flush(DispatcherPriority.DataBind);
            AssertSameInstant(mon, null, false);

            Assert(mon.EmptyBroadcasts == 0, $"elapsed transitions triggered {mon.EmptyBroadcasts} full broadcast(s)");
            Assert(mon.TotalCommandRefreshes == 0, $"elapsed transitions triggered {mon.TotalCommandRefreshes} command refresh(es)");
            Assert(mon.NamedPropertyCounts.GetValueOrDefault(nameof(FriendActivityBubbleViewModel.ElapsedText)) == 3,
                $"expected 3 ElapsedText notifications, got {mon.NamedPropertyCounts.GetValueOrDefault(nameof(FriendActivityBubbleViewModel.ElapsedText))}");
            Assert(mon.NamedPropertyCounts.GetValueOrDefault(nameof(FriendActivityBubbleViewModel.HasElapsed)) == 2,
                $"expected 2 HasElapsed notifications, got {mon.NamedPropertyCounts.GetValueOrDefault(nameof(FriendActivityBubbleViewModel.HasElapsed))}");
        }
        finally
        {
            group.Thinking.Reset();
            Flush(DispatcherPriority.ApplicationIdle);
        }
    }

    private static void VerifyDependentVisibilityTransition()
    {
        var friend = WorkPanelChecks.Friend("TimerDepVisFriend", Colors.CadetBlue, Colors.SteelBlue);
        var projectId = Guid.NewGuid();
        var group = new GroupViewModel("纯计时依赖可见性", "", [Colors.CadetBlue], [friend], new Channel())
        {
            ProjectId = projectId
        };
        var card = CreatePendingCard(projectId, friend, "合成待批卡");
        var row = new ActivityRowViewModel(ActivityBarViewModel.MemberKey(friend));
        row.Set(friend, friend.Name, string.Empty, false, null, null, null, null, null, null, string.Empty, "thinking");

        var bubble = new FriendActivityBubbleViewModel(group, friend, ActivityBarViewModel.MemberKey(friend));
        bubble.UpdateState([], [], [card], row, null, [], historical: false, new Dictionary<Guid, MessageItemViewModel>());

        using var mon = new BubbleMonitor(bubble);
        Assert(!bubble.HasProcessSummary && !bubble.HasFooter && bubble.HasBubbleSurface && !bubble.ShowInlineListAction,
            "dependent-visibility fixture prerequisites were not met");
        AssertSameInstant(mon, null, false);

        void TickElapsedOnly(string elapsed) => row.Set(row.Member, row.Name, string.Empty, false,
            null, null, null, null, null, null, elapsed, "thinking");

        TickElapsedOnly("1.0s");
        Flush(DispatcherPriority.DataBind);
        AssertSameInstant(mon, "1.0s", true);
        Assert(mon.Probe.HasProcessSummary && mon.Probe.HasFooter,
            "dependent visibility flags did not update to True/True on 1.0s");

        TickElapsedOnly("2.0s");
        Flush(DispatcherPriority.DataBind);
        AssertSameInstant(mon, "2.0s", true);

        TickElapsedOnly(string.Empty);
        Flush(DispatcherPriority.DataBind);
        AssertSameInstant(mon, null, false);
        Assert(!mon.Probe.HasProcessSummary && !mon.Probe.HasFooter,
            "dependent visibility flags did not revert to False/False on empty elapsed");

        Assert(mon.EmptyBroadcasts == 0 && mon.TotalCommandRefreshes == 0,
            $"dependent transitions triggered empty={mon.EmptyBroadcasts}, cmd={mon.TotalCommandRefreshes}");
        Assert(mon.NamedPropertyCounts.GetValueOrDefault(nameof(FriendActivityBubbleViewModel.HasProcessSummary)) == 2
            && mon.NamedPropertyCounts.GetValueOrDefault(nameof(FriendActivityBubbleViewModel.HasFooter)) == 2
            && mon.NamedPropertyCounts.GetValueOrDefault(nameof(FriendActivityBubbleViewModel.ShowInlineListAction)) == 0
            && mon.NamedPropertyCounts.GetValueOrDefault(nameof(FriendActivityBubbleViewModel.HasBubbleSurface)) == 0,
            "dependent visibility flags did not match expected notification counts (2/2/0/0)");
    }

    private static void VerifyLayoutDetailEntriesAndConverter()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var friends = Enumerable.Range(0, 5)
            .Select(i => WorkPanelChecks.Friend($"LayoutFriend{i}", Colors.Teal, Colors.SteelBlue))
            .ToArray();
        var group = new GroupViewModel("布局与详情纯计时", "", [Colors.Teal], friends, new Channel(), clock)
        {
            ProjectId = Guid.NewGuid()
        };
        var now = clock.GetUtcNow();
        friends[0].UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
        {
            Status = ReceiverStatuses.Live,
            Session = ReceiverSessionStates.Ready,
            Activity = ReceiverActivities.Responding,
            ActiveTurn = new ReceiverActiveTurn
            {
                ExecutionId = Guid.NewGuid(),
                ActionId = "layout-timer-action",
                StartedAt = now.AddSeconds(-12),
                NativeProgressAt = now.AddSeconds(-10)
            },
            ReportedAt = now,
            ExpiresAt = now.AddMinutes(10)
        }, true, now));
        group.Thinking.Update(friends);
        group.Thinking.SetPaused(true);

        using var layout = new ActivityBarLayout(group.Activity, group);
        layout.SetAvailableWidth(260);
        Assert(layout.HasOverflow && group.Activity.HasOverflow,
            "expected ActivityBarLayout and ActivityBarViewModel overflow state for 5 friends at 260 DIP");
        using var detail = new ActivityDetailViewModel(group, friends[0]);

        var activityProps = new List<string?>();
        group.Activity.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName != nameof(ActivityBarViewModel.HasRows))
                activityProps.Add(args.PropertyName);
        };
        var layoutProps = new List<string?>();
        layout.PropertyChanged += (_, args) => layoutProps.Add(args.PropertyName);
        var detailEmpty = 0;
        var detailElapsed = 0;
        detail.PropertyChanged += (_, args) =>
        {
            if (string.IsNullOrEmpty(args.PropertyName)) detailEmpty++;
            else if (args.PropertyName == nameof(ActivityDetailViewModel.ElapsedText)) detailElapsed++;
        };

        var initialEntries = group.Thinking.Entries;
        clock.Advance(TimeSpan.FromSeconds(1));
        group.Thinking.RefreshClock();
        clock.Advance(TimeSpan.FromSeconds(1));
        group.Thinking.RefreshClock();

        Assert(ReferenceEquals(initialEntries, group.Thinking.Entries),
            "ThinkingIndicatorViewModel.Entries reallocated on steady timer ticks");
        Assert(activityProps.Count == 0,
            $"ActivityBarViewModel emitted notifications on pure timer ticks while overflowing: [{string.Join(", ", activityProps)}]");
        Assert(layoutProps.Count == 0,
            $"ActivityBarLayout emitted notifications on pure timer ticks: [{string.Join(", ", layoutProps)}]");
        Assert(detailEmpty == 0 && detailElapsed == 2,
            $"ActivityDetailViewModel pure ticks expected 0 empty broadcasts and 2 ElapsedText updates, got empty={detailEmpty}, elapsed={detailElapsed}");

        var converter = new DigitSlotConverter();
        var values15 = new object[] { "15s", new FontFamily("Segoe UI"), 12.5d, FontWeights.SemiBold };
        var values16 = new object[] { "16s", new FontFamily("Segoe UI"), 12.5d, FontWeights.SemiBold };
        var valuesLong = new object[] { "1m 05s", new FontFamily("Segoe UI"), 12.5d, FontWeights.SemiBold };
        var valuesEmpty = new object[] { string.Empty, new FontFamily("Segoe UI"), 12.5d, FontWeights.SemiBold };
        var w15 = (double)converter.Convert(values15, typeof(double), "2", CultureInfo.InvariantCulture);
        var w16 = (double)converter.Convert(values16, typeof(double), "2", CultureInfo.InvariantCulture);
        var wLong = (double)converter.Convert(valuesLong, typeof(double), "2", CultureInfo.InvariantCulture);
        var wEmpty = (double)converter.Convert(valuesEmpty, typeof(double), "2", CultureInfo.InvariantCulture);
        Assert(w15 > 0 && w15 == w16 && wLong > w15 && wEmpty == 0d,
            $"DigitSlotConverter width mismatch: w15={w15}, w16={w16}, wLong={wLong}, wEmpty={wEmpty}");

        var samples = Enumerable.Range(10, 50)
            .Select(s => new object[] { $"{s}s", new FontFamily("Segoe UI"), 12.5d, FontWeights.SemiBold })
            .ToArray();
        _ = converter.Convert(samples[0], typeof(double), "2", CultureInfo.InvariantCulture);
        var allocBefore = GC.GetAllocatedBytesForCurrentThread();
        var sw = Stopwatch.StartNew();
        for (var i = 0; i < 1000; i++)
        {
            _ = converter.Convert(samples[i % samples.Length], typeof(double), "2", CultureInfo.InvariantCulture);
        }
        sw.Stop();
        var allocKib = (GC.GetAllocatedBytesForCurrentThread() - allocBefore) / 1024.0;
        Console.WriteLine($"INFO: DigitSlotConverter x1000: elapsed={sw.Elapsed.TotalMilliseconds:F3}ms alloc={allocKib:F1}KiB");

        group.Thinking.Reset();
    }

    private static void VerifyLiveRegionLifecycleAndReload()
    {
        // 1. Never-loaded live elements must not root themselves in static PropertyDescriptor maps.
        var neverLoadedRefs = CreateNeverLoadedLiveElements();
        ForceGc();
        Assert(neverLoadedRefs.All(r => !r.IsAlive),
            "never-loaded LiveRegion element remained alive after GC");

        // 2. Loaded -> Unloaded (container detach & window close) must release TextBlock, TextBox, and FriendActivityBubbleView.
        var detachedRefs = ExerciseLoadedThenDetachedLiveElements();
        ForceGc();
        Assert(detachedRefs.All(r => !r.IsAlive),
            "unloaded LiveRegion elements or detached FriendActivityBubbleView leaked after GC");

        var closedWindowRefs = ExerciseClosedWindowLiveElements();
        ForceGc();
        Assert(closedWindowRefs.All(r => !r.IsAlive),
            "LiveRegion elements inside closed Window leaked after GC");

        // 3. Reload (Loaded -> Unloaded -> Loaded) and IsLive toggles must keep active announcement without stacking handlers (both TextBlock and TextBox).
        VerifyReloadLifecycle(useTextBox: false);
        VerifyReloadLifecycle(useTextBox: true);

        // 4. Hidden-but-Loaded history lists/rows must suppress LiveRegion announcements and resume on return,
        //    without dropping visible two-pass alerts whose Text updates before Visibility switches from Collapsed.
        VerifyLiveRegionHiddenHistoryAndVisibleTwoPass();
    }

    private static void VerifyDetailMemberRenameDuringStoppingAndTimers()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var now = clock.GetUtcNow();
        var projectId = Guid.NewGuid();
        var agentId = Guid.NewGuid();
        var membershipId = Guid.NewGuid();
        var connectorId = Guid.NewGuid();
        var instanceId = Guid.NewGuid();
        var executionId = Guid.NewGuid();
        const string actionId = "detail-rename-stopping-action";
        const long generation = 3;

        var friend = new MemberViewModel("旧好友名", "developer", Colors.Teal, Colors.SteelBlue, Presence.Idle, "", [])
        {
            AgentId = agentId,
            MembershipId = membershipId,
            ParticipationConnectorId = connectorId
        };

        ReceiverTurnStopView? stalledStop = null;
        var admin = SearchChecksProxy.Make<IAdminService>((method, args) =>
        {
            if (method.Name != nameof(IAdminService.RequestReceiverTurnStopAsync))
                throw new NotSupportedException(method.Name);
            var cmd = (RequestReceiverTurnStopCommand)args![1]!;
            stalledStop = new ReceiverTurnStopView
            {
                RequestId = Guid.NewGuid(),
                MembershipId = cmd.MembershipId,
                ConnectorId = cmd.ExpectedConnectorId,
                ReceiverInstanceId = cmd.ExpectedReceiverInstanceId,
                Generation = cmd.ExpectedGeneration,
                ExecutionId = cmd.ExpectedExecutionId,
                ActionId = cmd.ExpectedActionId,
                State = "requested",
                RequestedAt = now
            };
            return Task.FromResult(new CommandResult<ReceiverTurnStopView>
            {
                RequestId = "synthetic-stalled-stop",
                CommandId = Guid.NewGuid(),
                Data = stalledStop
            });
        });
        var query = SearchChecksProxy.Make<IQueryService>((method, _) => throw new NotSupportedException(method.Name));
        var commands = SearchChecksProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name));
        var events = SearchChecksProxy.Make<IEventStreamService>((method, _) => throw new NotSupportedException(method.Name));
        var gateway = new ServiceGateway(query, commands, admin, events);

        var activeTurn = new ReceiverActiveTurn
        {
            ExecutionId = executionId,
            ActionId = actionId,
            StartedAt = now.AddSeconds(-15),
            NativeProgressAt = now.AddSeconds(-12)
        };
        ReceiverStatusView MakeStatusView() => new()
        {
            Status = ReceiverStatuses.Live,
            Session = ReceiverSessionStates.Ready,
            Activity = ReceiverActivities.Responding,
            ActivitySince = activeTurn.StartedAt,
            ActiveTurn = activeTurn,
            ReceiverInstanceId = instanceId,
            TurnStop = stalledStop,
            Workspace = new ReceiverWorkspaceReport { Generation = generation, RequestId = membershipId, State = "ready" },
            ReportedAt = now,
            ExpiresAt = now.AddMinutes(10),
            Capabilities = new Dictionary<string, ReceiverCapability>
            {
                [ReceiverCapabilityKeys.TurnControls] = new() { State = ReceiverCapabilityStates.Supported }
            }
        };
        MemberView MakeMemberView() => new()
        {
            AgentId = agentId,
            MembershipId = membershipId,
            ParticipationConnectorId = connectorId,
            Name = friend.Name,
            Role = friend.Role,
            Responsibilities = friend.Responsibilities ?? string.Empty,
            Permissions = friend.PermissionKeys,
            Archived = false,
            Version = friend.Version ?? 1,
            ActiveRunCount = 0,
            Workspace = new ReceiverWorkspaceView
            {
                Generation = generation,
                RequestId = membershipId,
                HistoryAfterEventSeq = 0,
                State = "ready",
                Applied = new ReceiverWorkspaceReport { Generation = generation, RequestId = membershipId, State = "ready" }
            },
            Receiver = MakeStatusView()
        };
        ReceiverTurnTargetView MakeTargetView() => new()
        {
            ProjectId = projectId,
            ProjectName = "详情改名回归群",
            AgentId = agentId,
            AgentName = friend.Name,
            MembershipId = membershipId,
            ConnectorId = connectorId,
            ReceiverInstanceId = instanceId,
            Generation = generation,
            ActiveTurn = activeTurn,
            TurnStop = stalledStop,
            CanStop = stalledStop is null
        };

        friend.UpdateReceiver(ReceiverStatusViewModel.From(MakeStatusView(), true, now));
        var group = new GroupViewModel("详情改名回归", "", [Colors.Teal], [friend], new Channel(), clock)
        {
            ProjectId = projectId
        };
        group.Thinking.Update([friend]);
        group.Thinking.SetPaused(true);

        using var controls = new ReceiverTurnControlsViewModel(gateway, projectId);
        void SyncControls() => controls.ApplySnapshot([MakeTargetView()], [MakeMemberView()]);
        controls.Refresh = () => { SyncControls(); return Task.CompletedTask; };
        group.SetTurnControls(controls);
        SyncControls();

        using var detail = new ActivityDetailViewModel(group, friend);
        var boundNameBlock = new TextBlock();
        boundNameBlock.SetBinding(TextBlock.TextProperty, new Binding(nameof(ActivityDetailViewModel.Name)) { Source = detail, Mode = BindingMode.OneWay });
        var boundTipBlock = new TextBlock();
        boundTipBlock.SetBinding(TextBlock.ToolTipProperty, new Binding(nameof(ActivityDetailViewModel.TurnTip)) { Source = detail, Mode = BindingMode.OneWay });
        var window = new Window
        {
            Width = 320,
            Height = 160,
            ShowActivated = false,
            ShowInTaskbar = false,
            DataContext = detail,
            Content = new StackPanel { Children = { boundNameBlock, boundTipBlock } }
        };
        window.SetBinding(Window.TitleProperty, new Binding(nameof(ActivityDetailViewModel.Title)) { Source = detail, Mode = BindingMode.OneWay });

        var detailEmpty = 0;
        var detailProps = new List<string>();
        detail.PropertyChanged += (_, args) =>
        {
            if (string.IsNullOrEmpty(args.PropertyName)) detailEmpty++;
            else detailProps.Add(args.PropertyName);
        };

        try
        {
            window.Show();
            Flush(DispatcherPriority.Loaded);
            Assert(detail.Turn == MemberTurnAction.Stop && detail.Name == "旧好友名" && boundNameBlock.Text == "旧好友名",
                $"initial detail state wrong: Turn={detail.Turn}, Name={detail.Name}, Bound={boundNameBlock.Text}");

            // Trigger Pause and keep receipt stalled in "requested" -> Turn == Stopping (TurnTip no longer includes Name).
            detail.TurnCommand.Execute(null);
            WaitUntil(() => detail.Turn == MemberTurnAction.Stopping, 2000, "ActivityDetailViewModel entering Stopping");
            Flush(DispatcherPriority.DataBind);
            Assert(!detail.TurnTip.Contains("旧好友名", StringComparison.Ordinal),
                $"Stopping TurnTip unexpectedly included Name: '{detail.TurnTip}'");

            detailEmpty = 0;
            detailProps.Clear();

            // 1. Pure timer tick while Stopping must emit only ElapsedText and 0 full broadcasts.
            clock.Advance(TimeSpan.FromSeconds(1));
            group.Thinking.RefreshClock();
            Flush(DispatcherPriority.DataBind);
            Assert(detailEmpty == 0 && detailProps.SequenceEqual([nameof(ActivityDetailViewModel.ElapsedText)]),
                $"Stopping pure timer tick emitted unexpected notifications: empty={detailEmpty}, props=[{string.Join(", ", detailProps)}]");

            // 2. Rename while Stopping must emit targeted Name + Title notifications and keep 0 full broadcasts.
            detailEmpty = 0;
            detailProps.Clear();
            friend.UpdateProfile("改名后Stopping", friend.Role, friend.RoleKey ?? string.Empty, friend.Responsibilities, friend.PermissionKeys,
                (friend.Version ?? 1) + 1, friend.MembershipId, friend.ParticipationConnectorId, friend.ParticipationState,
                friend.ParticipationContextVersion, friend.ParticipationUpdatedAt);
            Flush(DispatcherPriority.DataBind);

            Assert(detail.Turn == MemberTurnAction.Stopping, "member rename changed Stopping turn state");
            Assert(detailEmpty == 0, $"member rename during Stopping emitted {detailEmpty} full broadcast(s)");
            Assert(detailProps.Contains(nameof(ActivityDetailViewModel.Name))
                && detailProps.Contains(nameof(ActivityDetailViewModel.Title)),
                $"member rename during Stopping missed Name/Title notification: [{string.Join(", ", detailProps)}]");
            Assert(detail.Name == "改名后Stopping"
                && boundNameBlock.Text == "改名后Stopping"
                && detail.Title.StartsWith("改名后Stopping", StringComparison.Ordinal)
                && window.Title == detail.Title,
                $"detail header/window title stayed stale after rename during Stopping: vmName='{detail.Name}', boundName='{boundNameBlock.Text}', winTitle='{window.Title}'");

            // 3. Subsequent pure timer tick still emits only ElapsedText and 0 empty broadcasts.
            detailEmpty = 0;
            detailProps.Clear();
            clock.Advance(TimeSpan.FromSeconds(1));
            group.Thinking.RefreshClock();
            Flush(DispatcherPriority.DataBind);
            Assert(detailEmpty == 0 && detailProps.SequenceEqual([nameof(ActivityDetailViewModel.ElapsedText)]),
                $"post-rename Stopping timer tick emitted unexpected notifications: empty={detailEmpty}, props=[{string.Join(", ", detailProps)}]");

            // 4. Rename while Stop state must also update Name, Title, and TurnTip without empty broadcast.
            stalledStop = null;
            using var stopControls = new ReceiverTurnControlsViewModel(gateway, projectId);
            group.SetTurnControls(stopControls);
            stopControls.ApplySnapshot([MakeTargetView()], [MakeMemberView()]);
            Flush(DispatcherPriority.DataBind);
            Assert(detail.Turn == MemberTurnAction.Stop, $"expected Stop state after resetting controls, got {detail.Turn}");

            detailEmpty = 0;
            detailProps.Clear();
            friend.UpdateProfile("改名后Stop", friend.Role, friend.RoleKey ?? string.Empty, friend.Responsibilities, friend.PermissionKeys,
                (friend.Version ?? 1) + 1, friend.MembershipId, friend.ParticipationConnectorId, friend.ParticipationState,
                friend.ParticipationContextVersion, friend.ParticipationUpdatedAt);
            Flush(DispatcherPriority.DataBind);
            Assert(detailEmpty == 0, $"member rename during Stop emitted {detailEmpty} full broadcast(s)");
            Assert(detailProps.Contains(nameof(ActivityDetailViewModel.Name))
                && detailProps.Contains(nameof(ActivityDetailViewModel.Title))
                && detailProps.Contains(nameof(ActivityDetailViewModel.TurnTip)),
                $"member rename during Stop missed Name/Title/TurnTip notifications: [{string.Join(", ", detailProps)}]");
            Assert(detail.TurnTip.Contains("改名后Stop", StringComparison.Ordinal)
                && Equals(boundTipBlock.ToolTip, detail.TurnTip)
                && window.Title == detail.Title
                && boundNameBlock.Text == "改名后Stop",
                $"TurnTip or bindings did not update after rename in Stop state: tip='{detail.TurnTip}', bound='{boundTipBlock.ToolTip}'");
        }
        finally
        {
            window.Close();
            group.Thinking.Reset();
            Flush(DispatcherPriority.ApplicationIdle);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference[] CreateNeverLoadedLiveElements()
    {
        var tb = new TextBlock { Text = "never-loaded" };
        LiveRegion.SetIsLive(tb, true);
        var box = new TextBox { Text = "never-loaded-box" };
        LiveRegion.SetIsLive(box, true);
        return [new WeakReference(tb), new WeakReference(box)];
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference[] ExerciseLoadedThenDetachedLiveElements()
    {
        var host = new StackPanel();
        var window = new Window
        {
            Width = 420,
            Height = 320,
            ShowActivated = false,
            ShowInTaskbar = false,
            Content = host
        };
        window.Show();
        try
        {
            var tb = new TextBlock { Text = "initial" };
            LiveRegion.SetIsLive(tb, true);
            var box = new TextBox { Text = "initial-box" };
            LiveRegion.SetIsLive(box, true);

            var friend = WorkPanelChecks.Friend("LeakFriend", Colors.Teal, Colors.SteelBlue);
            var projectId = Guid.NewGuid();
            var group = new GroupViewModel("LiveRegion泄露", "", [Colors.Teal], [friend], new Channel())
            {
                ProjectId = projectId
            };
            var card = CreatePendingCard(projectId, friend, "合成危险审批卡", dangerous: true);
            var bubbleVm = new FriendActivityBubbleViewModel(group, friend, ActivityBarViewModel.MemberKey(friend));
            bubbleVm.UpdateState([], [], [card], null, null, [], false, new Dictionary<Guid, MessageItemViewModel>());
            var bubbleView = new FriendActivityBubbleView { DataContext = bubbleVm };

            host.Children.Add(tb);
            host.Children.Add(box);
            host.Children.Add(bubbleView);
            Flush(DispatcherPriority.Loaded);
            Assert(tb.IsLoaded && box.IsLoaded && bubbleView.IsLoaded, "expected elements to load before detach");

            var refs = new[] { new WeakReference(tb), new WeakReference(box), new WeakReference(bubbleView) };
            // Exercise detach -> reload -> detach on live elements including FriendActivityBubbleView before GC.
            host.Children.Clear();
            Flush(DispatcherPriority.Loaded);
            Assert(!tb.IsLoaded && !box.IsLoaded && !bubbleView.IsLoaded, "expected elements to unload after initial detach");
            host.Children.Add(tb);
            host.Children.Add(box);
            host.Children.Add(bubbleView);
            Flush(DispatcherPriority.Loaded);
            Assert(tb.IsLoaded && box.IsLoaded && bubbleView.IsLoaded, "expected elements to reload after re-attach");
            host.Children.Clear();
            Flush(DispatcherPriority.Loaded);
            Assert(!tb.IsLoaded && !box.IsLoaded && !bubbleView.IsLoaded, "expected elements to unload after final detach");
            return refs;
        }
        finally
        {
            window.Close();
            Flush(DispatcherPriority.ApplicationIdle);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference[] ExerciseClosedWindowLiveElements()
    {
        var refs = OpenAndCloseWindowWithLiveElements();
        Flush(DispatcherPriority.ApplicationIdle);
        return refs;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference[] OpenAndCloseWindowWithLiveElements()
    {
        var tb = new TextBlock { Text = "win-tb" };
        LiveRegion.SetIsLive(tb, true);
        var box = new TextBox { Text = "win-box" };
        LiveRegion.SetIsLive(box, true);
        var panel = new StackPanel();
        panel.Children.Add(tb);
        panel.Children.Add(box);
        var window = new Window
        {
            Width = 300,
            Height = 200,
            ShowActivated = false,
            ShowInTaskbar = false,
            Content = panel
        };
        window.Show();
        Flush(DispatcherPriority.Loaded);
        window.Close();
        Flush(DispatcherPriority.Loaded);
        return [new WeakReference(tb), new WeakReference(box), new WeakReference(window)];
    }

    private static InteractionCardViewModel CreatePendingCard(Guid projectId, MemberViewModel friend, string title, bool dangerous = false)
    {
        var cardId = Guid.NewGuid();
        var msgId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var card = new InteractionCardViewModel(cardId, msgId, friend, title, now, (_, _) => Task.CompletedTask);
        card.Apply(new InteractionView
        {
            InteractionId = cardId,
            ProjectId = projectId,
            MessageId = msgId,
            RequesterAgentId = friend.AgentId ?? Guid.NewGuid(),
            RequesterConnectorId = Guid.NewGuid(),
            Kind = dangerous ? InteractionKinds.ToolApproval : InteractionKinds.Confirm,
            Title = title,
            Options = [],
            AllowText = false,
            Action = dangerous
                ? new InteractionAction
                {
                    Tool = "command",
                    Summary = "rm -rf ./synthetic-temp",
                    Scope = "workspace",
                    Fingerprint = "synthetic-live-region-fp"
                }
                : null,
            State = InteractionStates.Pending,
            Version = 1,
            CreatedAt = now,
            ExpiresAt = now.AddHours(1)
        });
        return card;
    }

    private static void VerifyReloadLifecycle(bool useTextBox)
    {
        var controlRef = RunLiveRegionReloadCycle(useTextBox);
        ForceGc();
        Assert(!controlRef.IsAlive,
            $"LiveRegion ({(useTextBox ? "TextBox" : "TextBlock")}) leaked after reload cycle (likely duplicate handler retained after single unload)");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference RunLiveRegionReloadCycle(bool useTextBox)
    {
        var kind = useTextBox ? "TextBox" : "TextBlock";
        var controlId = useTextBox ? "LiveProbeBox" : "LiveProbeBlock";
        var control = useTextBox
            ? (FrameworkElement)new TextBox { Name = controlId }
            : new TextBlock { Name = controlId };
        AutomationProperties.SetAutomationId(control, controlId);
        LiveRegion.SetIsLive(control, true);
        LiveRegion.SetIsAssertive(control, true);

        void SetText(string value)
        {
            if (control is TextBox box) box.Text = value;
            else ((TextBlock)control).Text = value;
        }

        var announcedCount = 0;
        void OnAnnounced(FrameworkElement element)
        {
            if (ReferenceEquals(element, control)) announcedCount++;
        }
        LiveRegion.AnnouncedForTesting += OnAnnounced;

        // Before Loaded: PropertyDescriptor handler must not be attached yet.
        AutomationProperties.SetLiveSetting(control, AutomationLiveSetting.Polite);
        SetText("before-load");
        Assert(AutomationProperties.GetLiveSetting(control) == AutomationLiveSetting.Polite
            && UIElementAutomationPeer.FromElement(control) is null
            && announcedCount == 0,
            $"LiveRegion ({kind}) reacted before initial Loaded (announced={announcedCount})");

        var panel = new StackPanel();
        panel.Children.Add(control);
        var window = new Window
        {
            Width = 360,
            Height = 200,
            ShowActivated = false,
            ShowInTaskbar = false,
            Title = "LiveRegion reload probe",
            Content = panel
        };
        try
        {
            window.Show();
            Flush(DispatcherPriority.Loaded);
            Assert(control.IsLoaded && AutomationProperties.GetLiveSetting(control) == AutomationLiveSetting.Assertive,
                $"LiveRegion ({kind}) did not activate on initial Loaded");

            AutomationProperties.SetLiveSetting(control, AutomationLiveSetting.Polite);
            SetText(string.Empty);
            Assert(AutomationProperties.GetLiveSetting(control) == AutomationLiveSetting.Polite && announcedCount == 0,
                $"LiveRegion ({kind}) reacted to empty text (announced={announcedCount})");

            SetText("first-notice");
            Assert(AutomationProperties.GetLiveSetting(control) == AutomationLiveSetting.Assertive
                && UIElementAutomationPeer.FromElement(control) is not null
                && announcedCount == 1,
                $"LiveRegion ({kind}) expected 1 initial announcement, got {announcedCount}");

            // Unloaded must detach ValueChanged so text edits while detached do not fire OnTextChanged.
            window.Content = null;
            Flush(DispatcherPriority.Loaded);
            Assert(!control.IsLoaded, $"control ({kind}) stayed loaded after detaching content");

            AutomationProperties.SetLiveSetting(control, AutomationLiveSetting.Polite);
            SetText("while-unloaded");
            Assert(AutomationProperties.GetLiveSetting(control) == AutomationLiveSetting.Polite && announcedCount == 1,
                $"LiveRegion ({kind}) remained subscribed while Unloaded (announced={announcedCount})");

            // Reload must re-subscribe cleanly so subsequent changes announce once (not twice).
            window.Content = panel;
            Flush(DispatcherPriority.Loaded);
            Assert(control.IsLoaded && AutomationProperties.GetLiveSetting(control) == AutomationLiveSetting.Assertive,
                $"LiveRegion ({kind}) did not re-sync LiveSetting on reload");

            AutomationProperties.SetLiveSetting(control, AutomationLiveSetting.Polite);
            SetText("second-notice");
            Assert(AutomationProperties.GetLiveSetting(control) == AutomationLiveSetting.Assertive && announcedCount == 2,
                $"LiveRegion ({kind}) expected 1 announcement on reload (total 2), got {announcedCount}");

            // Toggle IsLive false -> true while loaded, unload, then reload; must announce once without handler stacking.
            LiveRegion.SetIsLive(control, false);
            AutomationProperties.SetLiveSetting(control, AutomationLiveSetting.Polite);
            SetText("while-disabled");
            Assert(AutomationProperties.GetLiveSetting(control) == AutomationLiveSetting.Polite && announcedCount == 2,
                $"LiveRegion ({kind}) reacted while IsLive=false (announced={announcedCount})");

            LiveRegion.SetIsLive(control, true);
            Assert(AutomationProperties.GetLiveSetting(control) == AutomationLiveSetting.Assertive,
                $"LiveRegion ({kind}) did not re-subscribe when IsLive toggled true while loaded");

            window.Content = null;
            Flush(DispatcherPriority.Loaded);
            window.Content = panel;
            Flush(DispatcherPriority.Loaded);
            AutomationProperties.SetLiveSetting(control, AutomationLiveSetting.Polite);
            SetText("third-notice");
            Assert(AutomationProperties.GetLiveSetting(control) == AutomationLiveSetting.Assertive && announcedCount == 3,
                $"LiveRegion ({kind}) expected 1 announcement after toggle+reload (total 3), got {announcedCount}");

            return new WeakReference(control);
        }
        finally
        {
            LiveRegion.AnnouncedForTesting -= OnAnnounced;
            panel.Children.Clear();
            window.Content = null;
            window.Close();
            Flush(DispatcherPriority.ApplicationIdle);
        }
    }

    private static void VerifyLiveRegionHiddenHistoryAndVisibleTwoPass()
    {
        var announced = new List<FrameworkElement>();
        void OnAnnounced(FrameworkElement element) => announced.Add(element);
        LiveRegion.AnnouncedForTesting += OnAnnounced;

        // Visible two-pass alerts: Text updates while Visibility == Collapsed before Visibility switches to Visible.
        var selfCollapsedAlert = new TextBlock { Visibility = Visibility.Collapsed };
        LiveRegion.SetIsLive(selfCollapsedAlert, true);
        var wrappedAlertText = new TextBlock();
        LiveRegion.SetIsLive(wrappedAlertText, true);
        var collapsedWrapper = new DockPanel { Visibility = Visibility.Collapsed };
        collapsedWrapper.Children.Add(wrappedAlertText);

        // Cached history lists matching afacb58 (Grid host keeping inactive ListBoxes Loaded with Visibility.Hidden).
        var listA = new ListBox();
        var listB = new ListBox { Visibility = Visibility.Hidden };
        var rowAStatus = new TextBlock();
        var rowAError = new TextBlock();
        LiveRegion.SetIsLive(rowAStatus, true);
        LiveRegion.SetIsLive(rowAError, true);
        var rowA = new StackPanel();
        rowA.Children.Add(rowAStatus);
        rowA.Children.Add(rowAError);
        listA.Items.Add(rowA);

        var rowBStatus = new TextBlock();
        LiveRegion.SetIsLive(rowBStatus, true);
        listB.Items.Add(rowBStatus);

        var historyHostGrid = new Grid();
        historyHostGrid.Children.Add(listA);
        historyHostGrid.Children.Add(listB);

        var root = new StackPanel();
        root.Children.Add(selfCollapsedAlert);
        root.Children.Add(collapsedWrapper);
        root.Children.Add(historyHostGrid);

        var window = new Window
        {
            Width = 420,
            Height = 320,
            ShowActivated = false,
            ShowInTaskbar = false,
            Title = "LiveRegion hidden history and visible two-pass probe",
            Content = root
        };
        try
        {
            window.Show();
            Flush(DispatcherPriority.Loaded);
            Assert(listA.IsLoaded && listB.IsLoaded && rowAStatus.IsLoaded && rowBStatus.IsLoaded,
                "expected both visible and hidden history controls to stay Loaded");

            // 1. Visible page two-pass updates (Text first while Collapsed) must NOT miss initial announcements.
            announced.Clear();
            selfCollapsedAlert.Text = "可见页首次折叠提示";
            wrappedAlertText.Text = "外层折叠面板首次错误";
            Assert(announced.Count == 2 && ReferenceEquals(announced[0], selfCollapsedAlert) && ReferenceEquals(announced[1], wrappedAlertText),
                $"visible two-pass Collapsed alert missed initial announcement (count={announced.Count})");
            selfCollapsedAlert.Visibility = Visibility.Visible;
            collapsedWrapper.Visibility = Visibility.Visible;

            // 2. Active history list A announces while Visible; hidden cached list B suppresses while Hidden.
            announced.Clear();
            rowAStatus.Text = "等待审批";
            rowBStatus.Text = "后台会话静默消息";
            Assert(announced.Count == 1 && ReferenceEquals(announced[0], rowAStatus),
                $"expected only visible listA to announce, got {announced.Count}");

            // 3. Switch A -> B: A stays Loaded with Visibility = Hidden; approval/operation/error changes on A must suppress.
            listA.Visibility = Visibility.Hidden;
            listB.Visibility = Visibility.Visible;
            Flush(DispatcherPriority.Loaded);
            Assert(listA.IsLoaded && rowAStatus.IsLoaded && listA.Visibility == Visibility.Hidden && listB.Visibility == Visibility.Visible,
                "hidden history swap did not keep listA Loaded+Hidden");

            announced.Clear();
            rowAStatus.Text = "已回答 · 已批准";
            rowAError.Text = "操作失败：权限过期";
            rowBStatus.Text = "当前会话B最新状态";
            Assert(announced.Count == 1 && ReferenceEquals(announced[0], rowBStatus),
                $"hidden listA leaked announcement or visible listB failed (count={announced.Count})");

            // 4. Hidden-but-Loaded synthetic row suppresses while Hidden and resumes when Visible.
            listB.Visibility = Visibility.Hidden;
            listA.Visibility = Visibility.Visible;
            rowA.Visibility = Visibility.Hidden;
            Flush(DispatcherPriority.Loaded);
            Assert(rowAStatus.IsLoaded && rowA.Visibility == Visibility.Hidden,
                "synthetic row did not stay Loaded+Hidden");

            announced.Clear();
            rowAStatus.Text = "隐藏合成行内部状态变更";
            rowAError.Text = "隐藏合成行错误变更";
            Assert(announced.Count == 0, $"hidden-but-Loaded synthetic row announced {announced.Count} time(s)");

            rowA.Visibility = Visibility.Visible;
            Flush(DispatcherPriority.Loaded);

            // 5. Returning to cached listA (Visible) must restore LiveRegion announcements.
            announced.Clear();
            rowAStatus.Text = "返回会话A后的新状态";
            rowAError.Text = "返回会话A后的新错误";
            Assert(announced.Count == 2 && ReferenceEquals(announced[0], rowAStatus) && ReferenceEquals(announced[1], rowAError),
                $"returning to cached listA did not restore announcements (count={announced.Count})");
        }
        finally
        {
            LiveRegion.AnnouncedForTesting -= OnAnnounced;
            window.Content = null;
            window.Close();
            Flush(DispatcherPriority.ApplicationIdle);
        }
    }

    private static void ForceGc()
    {
        for (var i = 0; i < 3; i++)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
        }
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
    }

    private static void AssertSameInstant(BubbleMonitor mon, string? expectedElapsed, bool expectedHasElapsed)
    {
        var b = mon.Bubble;
        var p = mon.Probe;
        var elapsedMatches = string.IsNullOrEmpty(expectedElapsed)
            ? string.IsNullOrEmpty(p.ElapsedText)
            : p.ElapsedText == expectedElapsed;
        Assert(elapsedMatches && p.HasElapsed == expectedHasElapsed,
            $"unexpected bound ElapsedText/HasElapsed: got '{p.ElapsedText}'/{p.HasElapsed}, expected '{expectedElapsed}'/{expectedHasElapsed}");
        Assert((p.ElapsedText ?? string.Empty) == (b.ElapsedText ?? string.Empty)
            && p.HasElapsed == b.HasElapsed
            && p.HasProcessSummary == b.HasProcessSummary
            && p.HasFooter == b.HasFooter
            && p.ShowInlineListAction == b.ShowInlineListAction
            && p.HasBubbleSurface == b.HasBubbleSurface,
            $"WPF bindings diverged from VM: probe=[{p.ElapsedText},{p.HasElapsed},{p.HasProcessSummary},{p.HasFooter},{p.ShowInlineListAction},{p.HasBubbleSurface}], vm=[{b.ElapsedText},{b.HasElapsed},{b.HasProcessSummary},{b.HasFooter},{b.ShowInlineListAction},{b.HasBubbleSurface}]");
    }

    private static void WaitUntil(Func<bool> condition, int timeoutMs, string description)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.ElapsedMilliseconds > timeoutMs)
                throw new TimeoutException($"Timed out after {timeoutMs}ms waiting for: {description}");
            Pause(25);
        }
    }

    private static void Pause(int milliseconds)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(milliseconds) };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    private static void Flush(DispatcherPriority priority)
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(priority, () => frame.Continue = false);
        Dispatcher.PushFrame(frame);
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class BubbleBindingProbe : DependencyObject
    {
        public static readonly DependencyProperty ElapsedTextProperty =
            DependencyProperty.Register(nameof(ElapsedText), typeof(string), typeof(BubbleBindingProbe));
        public static readonly DependencyProperty HasElapsedProperty =
            DependencyProperty.Register(nameof(HasElapsed), typeof(bool), typeof(BubbleBindingProbe));
        public static readonly DependencyProperty HasProcessSummaryProperty =
            DependencyProperty.Register(nameof(HasProcessSummary), typeof(bool), typeof(BubbleBindingProbe));
        public static readonly DependencyProperty HasFooterProperty =
            DependencyProperty.Register(nameof(HasFooter), typeof(bool), typeof(BubbleBindingProbe));
        public static readonly DependencyProperty ShowInlineListActionProperty =
            DependencyProperty.Register(nameof(ShowInlineListAction), typeof(bool), typeof(BubbleBindingProbe));
        public static readonly DependencyProperty HasBubbleSurfaceProperty =
            DependencyProperty.Register(nameof(HasBubbleSurface), typeof(bool), typeof(BubbleBindingProbe));

        public string? ElapsedText => (string?)GetValue(ElapsedTextProperty);
        public bool HasElapsed => (bool)GetValue(HasElapsedProperty);
        public bool HasProcessSummary => (bool)GetValue(HasProcessSummaryProperty);
        public bool HasFooter => (bool)GetValue(HasFooterProperty);
        public bool ShowInlineListAction => (bool)GetValue(ShowInlineListActionProperty);
        public bool HasBubbleSurface => (bool)GetValue(HasBubbleSurfaceProperty);

        public BubbleBindingProbe(FriendActivityBubbleViewModel source)
        {
            Bind(ElapsedTextProperty, source, nameof(FriendActivityBubbleViewModel.ElapsedText));
            Bind(HasElapsedProperty, source, nameof(FriendActivityBubbleViewModel.HasElapsed));
            Bind(HasProcessSummaryProperty, source, nameof(FriendActivityBubbleViewModel.HasProcessSummary));
            Bind(HasFooterProperty, source, nameof(FriendActivityBubbleViewModel.HasFooter));
            Bind(ShowInlineListActionProperty, source, nameof(FriendActivityBubbleViewModel.ShowInlineListAction));
            Bind(HasBubbleSurfaceProperty, source, nameof(FriendActivityBubbleViewModel.HasBubbleSurface));
        }

        private void Bind(DependencyProperty dp, object source, string path) =>
            BindingOperations.SetBinding(this, dp, new Binding(path) { Source = source, Mode = BindingMode.OneWay });

        public void Clear() => BindingOperations.ClearAllBindings(this);
    }

    private sealed class BubbleMonitor : IDisposable
    {
        public FriendActivityBubbleViewModel Bubble { get; }
        public BubbleBindingProbe Probe { get; }
        public int EmptyBroadcasts { get; private set; }
        public int TotalCommandRefreshes { get; private set; }
        public Dictionary<string, int> NamedPropertyCounts { get; } = new(StringComparer.Ordinal);
        public List<string> ObservedElapsedTexts { get; } = [];
        private readonly (ICommand Command, EventHandler Handler)[] commands;

        public BubbleMonitor(FriendActivityBubbleViewModel bubble)
        {
            Bubble = bubble;
            Probe = new BubbleBindingProbe(bubble);
            if (!string.IsNullOrEmpty(bubble.ElapsedText))
                ObservedElapsedTexts.Add(bubble.ElapsedText);

            bubble.PropertyChanged += OnPropertyChanged;
            ICommand[] allCommands =
            [
                bubble.PreviousMessageCommand,
                bubble.NextMessageCommand,
                bubble.JumpToLatestCommand,
                bubble.PreviousPendingCommand,
                bubble.NextPendingCommand,
                bubble.TogglePendingDetailsCommand,
                bubble.ToggleTurnCommand
            ];
            commands = allCommands.Select(cmd =>
            {
                EventHandler handler = (_, _) => TotalCommandRefreshes++;
                cmd.CanExecuteChanged += handler;
                return (cmd, handler);
            }).ToArray();
        }

        private void OnPropertyChanged(object? sender, PropertyChangedEventArgs args)
        {
            if (string.IsNullOrEmpty(args.PropertyName)) EmptyBroadcasts++;
            else NamedPropertyCounts[args.PropertyName] = NamedPropertyCounts.GetValueOrDefault(args.PropertyName) + 1;

            var current = Bubble.ElapsedText;
            if (!string.IsNullOrEmpty(current) && (ObservedElapsedTexts.Count == 0 || ObservedElapsedTexts[^1] != current))
                ObservedElapsedTexts.Add(current);
        }

        public void Dispose()
        {
            Bubble.PropertyChanged -= OnPropertyChanged;
            foreach (var (cmd, handler) in commands) cmd.CanExecuteChanged -= handler;
            Probe.Clear();
        }
    }

    private sealed class ManualTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset now = start;
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan delta) => now += delta;
    }

    private sealed class Channel : IMessageChannel
    {
        public Task<SendOutcome> SendAsync(MessageItemViewModel message) =>
            Task.FromResult(new SendOutcome(SendState.Received));
    }
}
