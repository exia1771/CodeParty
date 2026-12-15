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
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.Views;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Contracts.Interactions;
using HarnessHub.Contracts.Receivers;

internal static class ActivityTimerPerfChecks
{
    public static void Run(int repeat = 1)
    {
        repeat = Math.Max(1, repeat);
        for (var round = 1; round <= repeat; round++)
        {
            VerifyRealTimerSteadyTicks(round);
            VerifyElapsedVisibilityTransitions(round);
            VerifyDependentVisibilityTransition();
            VerifyLayoutDetailEntriesAndConverter();
            VerifyLiveRegionLifecycleAndReload();
        }

        Console.WriteLine($"PASS: pure timer notifications targeted (0 empty broadcasts, 0 command refreshes), layout/detail/converter stable, and LiveRegion unsubscribes on unload and re-subscribes without stacking on reload ({repeat} round(s))");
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

        var bubbles = group.ChatItems.OfType<FriendActivityBubbleViewModel>().Where(b => !b.IsHistoricalSnapshot).ToArray();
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

        var bubble = group.ChatItems.OfType<FriendActivityBubbleViewModel>().First(b => !b.IsHistoricalSnapshot);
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

        // Before Loaded: PropertyDescriptor handler must not be attached yet.
        AutomationProperties.SetLiveSetting(control, AutomationLiveSetting.Polite);
        SetText("before-load");
        Assert(AutomationProperties.GetLiveSetting(control) == AutomationLiveSetting.Polite
            && UIElementAutomationPeer.FromElement(control) is null,
            $"LiveRegion ({kind}) reacted before initial Loaded");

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
            Assert(AutomationProperties.GetLiveSetting(control) == AutomationLiveSetting.Polite,
                $"LiveRegion ({kind}) reacted to empty text");

            SetText("first-notice");
            Assert(AutomationProperties.GetLiveSetting(control) == AutomationLiveSetting.Assertive
                && UIElementAutomationPeer.FromElement(control) is not null,
                $"LiveRegion ({kind}) did not announce non-empty change on initial load");

            // Unloaded must detach ValueChanged so text edits while detached do not fire OnTextChanged.
            window.Content = null;
            Flush(DispatcherPriority.Loaded);
            Assert(!control.IsLoaded, $"control ({kind}) stayed loaded after detaching content");

            AutomationProperties.SetLiveSetting(control, AutomationLiveSetting.Polite);
            SetText("while-unloaded");
            Assert(AutomationProperties.GetLiveSetting(control) == AutomationLiveSetting.Polite,
                $"LiveRegion ({kind}) remained subscribed while Unloaded");

            // Reload must re-subscribe cleanly so subsequent changes announce.
            window.Content = panel;
            Flush(DispatcherPriority.Loaded);
            Assert(control.IsLoaded && AutomationProperties.GetLiveSetting(control) == AutomationLiveSetting.Assertive,
                $"LiveRegion ({kind}) did not re-sync LiveSetting on reload");

            AutomationProperties.SetLiveSetting(control, AutomationLiveSetting.Polite);
            SetText("second-notice");
            Assert(AutomationProperties.GetLiveSetting(control) == AutomationLiveSetting.Assertive,
                $"LiveRegion ({kind}) did not announce after reload");

            // Toggle IsLive false -> true while loaded, unload, then reload; must stay clean with 1 handler.
            LiveRegion.SetIsLive(control, false);
            AutomationProperties.SetLiveSetting(control, AutomationLiveSetting.Polite);
            SetText("while-disabled");
            Assert(AutomationProperties.GetLiveSetting(control) == AutomationLiveSetting.Polite,
                $"LiveRegion ({kind}) reacted while IsLive=false");

            LiveRegion.SetIsLive(control, true);
            Assert(AutomationProperties.GetLiveSetting(control) == AutomationLiveSetting.Assertive,
                $"LiveRegion ({kind}) did not re-subscribe when IsLive toggled true while loaded");

            window.Content = null;
            Flush(DispatcherPriority.Loaded);
            window.Content = panel;
            Flush(DispatcherPriority.Loaded);
            AutomationProperties.SetLiveSetting(control, AutomationLiveSetting.Polite);
            SetText("third-notice");
            Assert(AutomationProperties.GetLiveSetting(control) == AutomationLiveSetting.Assertive,
                $"LiveRegion ({kind}) did not announce after toggle + reload");

            return new WeakReference(control);
        }
        finally
        {
            panel.Children.Clear();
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
