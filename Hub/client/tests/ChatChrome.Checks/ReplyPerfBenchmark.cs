using System.Diagnostics;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.Controls;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.Views.Chat;

/// <summary>
/// Repeatable synthetic benchmark for large inline-reply threads (`--reply-perf` / `--reply-profile`).
/// Covers small (3), reported (15), and heavy (45) reply counts on the real WPF ChatView:
/// scrolling through main chat + expanded thread (before/during/after StickyRoot),
/// jumping from far away to a deep reply, returning to root via StickyJump, and fold/unfold.
/// Synthetic data only — never user data.
/// </summary>
internal static class ReplyPerfBenchmark
{
    private static int s_bodyLoaded;
    private static int s_bodyUnloaded;
    private static int s_bodyTextChanged;
    private static int s_bodySizeChanged;
    private static int s_listItemLoaded;
    private static int s_listItemUnloaded;
    private static bool s_hooksInstalled;

    public static int Run(bool profile = false)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        var previousReduced = Motion.IsReduced;
        Motion.SetUserReduced(false);
        InstallHooks();
        var frame = new DispatcherFrame();
        var run = profile ? RunProfileAsync() : RunAllAsync();
        _ = run.ContinueWith(_ => Dispatcher.CurrentDispatcher.BeginInvoke(() => frame.Continue = false),
            TaskScheduler.FromCurrentSynchronizationContext());
        Dispatcher.PushFrame(frame);
        Motion.SetUserReduced(previousReduced);
        return run.GetAwaiter().GetResult();
    }

    private static void InstallHooks()
    {
        if (s_hooksInstalled) return;
        s_hooksInstalled = true;
        EventManager.RegisterClassHandler(typeof(SelectableMessage), FrameworkElement.LoadedEvent,
            new RoutedEventHandler((_, _) => s_bodyLoaded++));
        EventManager.RegisterClassHandler(typeof(SelectableMessage), FrameworkElement.UnloadedEvent,
            new RoutedEventHandler((_, _) => s_bodyUnloaded++));
        EventManager.RegisterClassHandler(typeof(SelectableMessage), TextBoxBase.TextChangedEvent,
            new TextChangedEventHandler((_, _) => s_bodyTextChanged++));
        EventManager.RegisterClassHandler(typeof(SelectableMessage), FrameworkElement.SizeChangedEvent,
            new SizeChangedEventHandler((_, _) => s_bodySizeChanged++));
        EventManager.RegisterClassHandler(typeof(ListBoxItem), FrameworkElement.LoadedEvent,
            new RoutedEventHandler((_, _) => s_listItemLoaded++));
        EventManager.RegisterClassHandler(typeof(ListBoxItem), FrameworkElement.UnloadedEvent,
            new RoutedEventHandler((_, _) => s_listItemUnloaded++));
    }

    private static void ResetCounters()
    {
        s_bodyLoaded = 0;
        s_bodyUnloaded = 0;
        s_bodyTextChanged = 0;
        s_bodySizeChanged = 0;
        s_listItemLoaded = 0;
        s_listItemUnloaded = 0;
    }

    private static async Task<int> RunAllAsync()
    {
        foreach (var replyCount in new[] { 3, 15, 45 })
        {
            await MeasureScenarioAsync(replyCount, longReplies: false, verbose: false);
        }
        foreach (var replyCount in new[] { 15, 45 })
        {
            await MeasureScenarioAsync(replyCount, longReplies: true, verbose: false);
        }
        return 0;
    }

    private static async Task<int> RunProfileAsync()
    {
        // Detailed diagnostic trace on 15(mixed) and 45(mixed) + StickyRoot ablation + jump from folded state.
        await MeasureScenarioAsync(15, longReplies: false, verbose: true);
        await MeasureScenarioAsync(45, longReplies: false, verbose: true);
        await RunStickyAblationAsync(15);
        await RunStickyAblationAsync(45);
        return 0;
    }

    private static async Task RunStickyAblationAsync(int replyCount)
    {
        Console.WriteLine($"--- STICKY ABLATION (replies={replyCount}, mixed) ---");
        var (group, root, replies) = CreateGroup(replyCount, longReplies: false);
        var hostVm = new BenchmarkChatHost(group, root);
        var view = new ChatView { DataContext = hostVm };
        var window = new Window
        {
            Content = view, Width = 1180, Height = 820, ShowActivated = false, ShowInTaskbar = false,
            Title = $"Sticky ablation — replies={replyCount}"
        };
        window.Show();
        try
        {
            var history = (ChatHistoryHost)view.FindName("MessageHistory")!;
            var sticky = (Grid)view.FindName("StickyRoot")!;
            await UntilAsync(() => !history.IsPreparing && history.ActiveList is { IsLoaded: true }, 15000);
            await Task.Delay(120);
            var list = history.ActiveList!;
            var viewer = Descendants<ScrollViewer>(list).First();

            // Jump to middle reply so StickyRoot is visible
            await view.JumpToMessageAsync(group, replies[replies.Count / 2].MessageId!.Value, CancellationToken.None);
            await FlushAsync(viewer, DispatcherPriority.ApplicationIdle);
            await Task.Delay(80);
            var startOffset = viewer.VerticalOffset;

            // A) Normal StickyRoot (with Effect.Card)
            var withEffect = await MeasureScrollLoopAsync(list, viewer, sticky, startOffset, steps: 30, stepPx: 90);

            // B) StickyRoot Effect removed
            var shadowBorder = sticky.Children.OfType<Border>().First();
            var savedEffect = shadowBorder.Effect;
            shadowBorder.Effect = null;
            await FlushAsync(viewer, DispatcherPriority.Render);
            var withoutEffect = await MeasureScrollLoopAsync(list, viewer, sticky, startOffset, steps: 30, stepPx: 90);
            shadowBorder.Effect = savedEffect;

            // C) Scroll via PageDown/PageUp across the ENTIRE thread boundary (from above root, through all replies, past root, and back)
            list.ScrollIntoView(group.Items[15]); // 5 messages above root
            await FlushAsync(viewer, DispatcherPriority.Loaded);
            await Task.Delay(80);
            var boundaryEvents = new List<string>();
            var stepTimes = new List<double>();
            ResetCounters();
            var pageSw = Stopwatch.StartNew();
            for (var dir = 0; dir < 2; dir++)
            {
                for (var s = 0; s < 30; s++)
                {
                    var bBefore = s_bodyLoaded;
                    var uBefore = s_bodyUnloaded;
                    var eBefore = viewer.ExtentHeight;
                    var oBefore = viewer.VerticalOffset;
                    var stickyBefore = sticky.Visibility == Visibility.Visible;
                    var t0 = Stopwatch.StartNew();
                    SignalWheel(viewer, down: dir == 0);
                    if (dir == 0) viewer.PageDown();
                    else viewer.PageUp();
                    await FlushAsync(viewer, DispatcherPriority.Render);
                    var stepMs = t0.Elapsed.TotalMilliseconds;
                    stepTimes.Add(stepMs);
                    await Task.Delay(16);
                    var eAfter = viewer.ExtentHeight;
                    var oAfter = viewer.VerticalOffset;
                    var stickyAfter = sticky.Visibility == Visibility.Visible;
                    var bDelta = s_bodyLoaded - bBefore;
                    var uDelta = s_bodyUnloaded - uBefore;
                    if (stepMs > 25 || Math.Abs(eAfter - eBefore) > 100 || stickyBefore != stickyAfter || bDelta > 3 || uDelta > 3)
                    {
                        boundaryEvents.Add($"  dir={(dir == 0 ? "DN" : "UP")} step={s:D2} ms={stepMs:F1} off={oBefore:F0}->{oAfter:F0} ext={eBefore:F0}->{eAfter:F0} sticky={stickyBefore}->{stickyAfter} ld={bDelta} unld={uDelta}");
                    }
                }
            }
            pageSw.Stop();

            Console.WriteLine($"  WITH_EFFECT   : {withEffect}");
            Console.WriteLine($"  NO_EFFECT     : {withoutEffect}");
            Console.WriteLine($"  PAGE_BOUNDARY : total={pageSw.Elapsed.TotalMilliseconds:F1}ms step_p50={Percentile(stepTimes, 0.5):F1}ms step_p95={Percentile(stepTimes, 0.95):F1}ms step_max={stepTimes.Max():F1}ms ld={s_bodyLoaded} unld={s_bodyUnloaded} txt={s_bodyTextChanged}");
            foreach (var ev in boundaryEvents.Take(25)) Console.WriteLine(ev);
        }
        finally
        {
            window.Close();
        }
    }

    private static async Task<PhaseMetrics> MeasureScrollLoopAsync(ListBox list, ScrollViewer viewer, Grid sticky, double startOffset, int steps, double stepPx)
    {
        viewer.ScrollToVerticalOffset(startOffset);
        await FlushAsync(viewer, DispatcherPriority.Render);
        await Task.Delay(40);
        return await MeasurePhaseAsync(list, viewer, sticky, async () =>
        {
            for (var i = 0; i < steps; i++)
            {
                SignalWheel(viewer, down: true);
                viewer.ScrollToVerticalOffset(Math.Min(viewer.ScrollableHeight, viewer.VerticalOffset + stepPx));
                await FlushAsync(viewer, DispatcherPriority.Render);
                await Task.Delay(16);
            }
            for (var i = 0; i < steps; i++)
            {
                SignalWheel(viewer, down: false);
                viewer.ScrollToVerticalOffset(Math.Max(0, viewer.VerticalOffset - stepPx));
                await FlushAsync(viewer, DispatcherPriority.Render);
                await Task.Delay(16);
            }
        });
    }

    private static async Task MeasureScenarioAsync(int replyCount, bool longReplies, bool verbose)
    {
        var label = longReplies ? $"replies={replyCount}(long)" : $"replies={replyCount}(mixed)";
        var (group, root, replies) = CreateGroup(replyCount, longReplies);
        var hostVm = new BenchmarkChatHost(group, root);
        var view = new ChatView { DataContext = hostVm };
        var window = new Window
        {
            Content = view,
            Width = 1180,
            Height = 820,
            ShowActivated = false,
            ShowInTaskbar = false,
            Title = $"Synthetic reply perf — {label}"
        };

        var prepare = Stopwatch.StartNew();
        window.Show();
        try
        {
            var history = (ChatHistoryHost)view.FindName("MessageHistory")!;
            var sticky = (Grid)view.FindName("StickyRoot")!;
            var stickyJump = (Button)view.FindName("StickyJump")!;
            await UntilAsync(() => !history.IsPreparing && history.ActiveList is { IsLoaded: true }, 15000);
            prepare.Stop();
            await Task.Delay(150);

            var list = history.ActiveList!;
            var viewer = Descendants<ScrollViewer>(list).First();

            // 1) Jump from bottom of chat (root is virtualized away) to a deep reply.
            var targetReply = replies[Math.Max(0, replies.Count - 2)];
            var jumpLog = new List<string>();
            var jumpMetrics = await MeasurePhaseAsync(list, viewer, sticky, async () =>
            {
                await view.JumpToMessageAsync(group, targetReply.MessageId!.Value, CancellationToken.None);
                await Task.Delay(80);
                await FlushAsync(viewer, DispatcherPriority.ApplicationIdle);
            }, verbose ? jumpLog : null);

            var visualsExpanded = CountVisuals(list);
            var selectableCount = Descendants<SelectableMessage>(list).Count();
            var rootContainer = list.ItemContainerGenerator.ContainerFromItem(root) as FrameworkElement;
            var rootHeight = rootContainer?.ActualHeight ?? 0;
            var sweepSpan = rootHeight > 0 ? rootHeight + 2400 : Math.Max(4000d, replyCount * (longReplies ? 1200d : 550d) + 2400d);

            // 2) Scroll sweep crossing from above root -> through entire thread -> past thread -> back up.
            var stickyAppearCount = 0;
            var stickyHideCount = 0;
            DependencyPropertyChangedEventHandler stickyHandler = (_, e) =>
            {
                if (e.NewValue is true) stickyAppearCount++;
                else stickyHideCount++;
            };
            sticky.IsVisibleChanged += stickyHandler;

            var sweepLog = new List<string>();
            var scrollMetrics = await MeasurePhaseAsync(list, viewer, sticky, async () =>
            {
                list.ScrollIntoView(group.Items[17]); // 3 messages before root
                await FlushAsync(viewer, DispatcherPriority.Loaded);
                await Task.Delay(50);

                var stepPx = Math.Max(180d, sweepSpan / 40.0);
                for (var i = 0; i < 42; i++)
                {
                    SignalWheel(viewer, down: true);
                    viewer.ScrollToVerticalOffset(Math.Min(viewer.ScrollableHeight, viewer.VerticalOffset + stepPx));
                    await FlushAsync(viewer, DispatcherPriority.Render);
                    await Task.Delay(16);
                }
                for (var i = 0; i < 42; i++)
                {
                    SignalWheel(viewer, down: false);
                    viewer.ScrollToVerticalOffset(Math.Max(0, viewer.VerticalOffset - stepPx));
                    await FlushAsync(viewer, DispatcherPriority.Render);
                    await Task.Delay(16);
                }
            }, verbose ? sweepLog : null);
            sticky.IsVisibleChanged -= stickyHandler;

            // 3) Wheel-style LineDown/LineUp in the StickyRoot-visible zone.
            var stickyZoneMetrics = await MeasurePhaseAsync(list, viewer, sticky, async () =>
            {
                await view.JumpToMessageAsync(group, replies[replies.Count / 2].MessageId!.Value, CancellationToken.None);
                await FlushAsync(viewer, DispatcherPriority.Render);
                await Task.Delay(40);
                for (var i = 0; i < 20; i++)
                {
                    SignalWheel(viewer, down: true);
                    viewer.LineDown();
                    viewer.LineDown();
                    viewer.LineDown();
                    await FlushAsync(viewer, DispatcherPriority.Render);
                    await Task.Delay(16);
                }
                for (var i = 0; i < 20; i++)
                {
                    SignalWheel(viewer, down: false);
                    viewer.LineUp();
                    viewer.LineUp();
                    viewer.LineUp();
                    await FlushAsync(viewer, DispatcherPriority.Render);
                    await Task.Delay(16);
                }
            });

            // 4) Return to original message via StickyJump click while StickyRoot is visible.
            await view.JumpToMessageAsync(group, targetReply.MessageId!.Value, CancellationToken.None);
            await FlushAsync(viewer, DispatcherPriority.Render);
            await Task.Delay(50);
            var stickyVisibleBeforeJump = sticky.Visibility == Visibility.Visible;
            var stickyJumpMetrics = await MeasurePhaseAsync(list, viewer, sticky, async () =>
            {
                if (sticky.Visibility == Visibility.Visible)
                {
                    Invoke(stickyJump);
                    await UntilAsync(() => sticky.Visibility != Visibility.Visible, 4000);
                    await Task.Delay(80);
                }
            });

            // 5) Fold via StickyFold and re-expand via ThreadToggle.
            await view.JumpToMessageAsync(group, targetReply.MessageId!.Value, CancellationToken.None);
            await FlushAsync(viewer, DispatcherPriority.Render);
            await Task.Delay(50);
            var stickyFoldBtn = Descendants<Button>(sticky)
                .FirstOrDefault(b => AutomationProperties.GetName(b) == "收起回复");
            var foldMetrics = await MeasurePhaseAsync(list, viewer, sticky, async () =>
            {
                if (stickyFoldBtn is not null && sticky.Visibility == Visibility.Visible)
                {
                    Invoke(stickyFoldBtn);
                    await UntilAsync(() => root.IsThreadFolded, 3000);
                    await Task.Delay(120);
                }
            });

            // Wait for root row to be realized after fold, then re-expand via bubble ThreadToggle
            list.ScrollIntoView(root);
            await UntilAsync(() => FindThreadToggle(list, root) is { IsVisible: true }, 3000);
            await FlushAsync(viewer, DispatcherPriority.Render);
            await Task.Delay(40);
            var bubbleToggle = FindThreadToggle(list, root);
            var expandMetrics = await MeasurePhaseAsync(list, viewer, sticky, async () =>
            {
                if (bubbleToggle is not null)
                {
                    Invoke(bubbleToggle);
                    await UntilAsync(() => root.IsThreadExpanded, 3000);
                    await Task.Delay(120);
                }
            });

            Console.WriteLine($"=== {label} === prepare={prepare.Elapsed.TotalMilliseconds:F1}ms list_items={list.Items.Count} visuals={visualsExpanded} selectables={selectableCount}");
            Console.WriteLine($"  JUMP_FROM_FAR : {jumpMetrics}");
            if (verbose) foreach (var line in jumpLog.Take(15)) Console.WriteLine("    " + line);
            Console.WriteLine($"  SCROLL_SWEEP  : {scrollMetrics} sticky_appear={stickyAppearCount} sticky_hide={stickyHideCount}");
            if (verbose) foreach (var line in sweepLog.Take(20)) Console.WriteLine("    " + line);
            Console.WriteLine($"  STICKY_ZONE   : {stickyZoneMetrics}");
            Console.WriteLine($"  STICKY_JUMP   : visible_before={stickyVisibleBeforeJump} {stickyJumpMetrics}");
            Console.WriteLine($"  STICKY_FOLD   : {foldMetrics}");
            Console.WriteLine($"  EXPAND_TOGGLE : {expandMetrics}");
        }
        finally
        {
            window.Close();
        }
    }

    private sealed record PhaseMetrics(
        double TotalMs,
        int Frames,
        double FrameP50,
        double FrameP95,
        double MaxFrameGapMs,
        int ScrollChangedCount,
        int LayoutUpdatedCount,
        int ExtentChanges,
        double MaxExtentDelta,
        int OffsetReversals,
        int StickyFrames,
        int BodyLoaded,
        int BodyUnloaded,
        int BodyTextChanged,
        int BodySizeChanged,
        int ListItemLoaded,
        int ListItemUnloaded)
    {
        public override string ToString() =>
            $"total={TotalMs:F1}ms frames={Frames} p50={FrameP50:F1}ms p95={FrameP95:F1}ms max_gap={MaxFrameGapMs:F1}ms " +
            $"scroll_ev={ScrollChangedCount} layout={LayoutUpdatedCount} extent_chg={ExtentChanges}(max={MaxExtentDelta:F0}) " +
            $"rev={OffsetReversals} sticky_frames={StickyFrames} body_ld={BodyLoaded}/unld={BodyUnloaded}/txt={BodyTextChanged}/sz={BodySizeChanged} row_ld={ListItemLoaded}/unld={ListItemUnloaded}";
    }

    private static async Task<PhaseMetrics> MeasurePhaseAsync(ListBox list, ScrollViewer viewer, Grid sticky, Func<Task> action, List<string>? log = null)
    {
        ResetCounters();
        var gaps = new List<double>();
        var lastTick = Stopwatch.GetTimestamp();
        var scrollEvents = 0;
        var layoutEvents = 0;
        var extentChanges = 0;
        var maxExtentDelta = 0d;
        var reversals = 0;
        var lastDelta = 0d;
        var stickyFrames = 0;

        ScrollChangedEventHandler onScroll = (_, e) =>
        {
            if (!ReferenceEquals(e.OriginalSource, viewer)) return;
            scrollEvents++;
            if (Math.Abs(e.ExtentHeightChange) > 0.5)
            {
                extentChanges++;
                maxExtentDelta = Math.Max(maxExtentDelta, Math.Abs(e.ExtentHeightChange));
            }
            if (Math.Abs(e.VerticalChange) > 2)
            {
                if (lastDelta != 0 && Math.Sign(e.VerticalChange) != Math.Sign(lastDelta)) reversals++;
                lastDelta = e.VerticalChange;
            }
            if (log is not null && (Math.Abs(e.ExtentHeightChange) > 100 || Math.Abs(e.VerticalChange) > 400))
            {
                log.Add($"scroll#{scrollEvents} v={e.VerticalOffset:F0} (dv={e.VerticalChange:+0;-0;0}) ext={e.ExtentHeight:F0} (dext={e.ExtentHeightChange:+0;-0;0}) sticky={sticky.Visibility == Visibility.Visible}");
            }
        };
        EventHandler onLayout = (_, _) => layoutEvents++;
        EventHandler onRender = (_, _) =>
        {
            var now = Stopwatch.GetTimestamp();
            var gap = (now - lastTick) * 1000.0 / Stopwatch.Frequency;
            gaps.Add(gap);
            if (log is not null && gap > 40)
            {
                log.Add($"frame_spike gap={gap:F1}ms v={viewer.VerticalOffset:F0} ext={viewer.ExtentHeight:F0} sticky={sticky.Visibility == Visibility.Visible} ld={s_bodyLoaded} unld={s_bodyUnloaded} txt={s_bodyTextChanged}");
            }
            lastTick = now;
            if (sticky.Visibility == Visibility.Visible) stickyFrames++;
        };

        viewer.ScrollChanged += onScroll;
        list.LayoutUpdated += onLayout;
        CompositionTarget.Rendering += onRender;
        var sw = Stopwatch.StartNew();
        try
        {
            await action();
        }
        finally
        {
            sw.Stop();
            CompositionTarget.Rendering -= onRender;
            list.LayoutUpdated -= onLayout;
            viewer.ScrollChanged -= onScroll;
        }

        return new PhaseMetrics(
            sw.Elapsed.TotalMilliseconds,
            gaps.Count,
            Percentile(gaps, 0.50),
            Percentile(gaps, 0.95),
            gaps.DefaultIfEmpty(0).Max(),
            scrollEvents,
            layoutEvents,
            extentChanges,
            maxExtentDelta,
            reversals,
            stickyFrames,
            s_bodyLoaded,
            s_bodyUnloaded,
            s_bodyTextChanged,
            s_bodySizeChanged,
            s_listItemLoaded,
            s_listItemUnloaded);
    }

    private static (GroupViewModel Group, MessageItemViewModel Root, List<MessageItemViewModel> Replies) CreateGroup(int replyCount, bool longReplies)
    {
        var codex = new MemberViewModel("Codex", "developer", Colors.MediumPurple, Colors.SlateBlue, Presence.Idle, "", [])
        { AgentId = Guid.NewGuid() };
        var peer = new MemberViewModel("小岚", "developer", Colors.Teal, Colors.CadetBlue, Presence.Idle, "", [])
        { AgentId = Guid.NewGuid() };
        var channel = new InstantChannel();
        var group = new GroupViewModel("合成大量回复性能基准", "固定测试", [Colors.Teal, Colors.CadetBlue], [codex, peer], channel);
        var at = DateTimeOffset.UtcNow.AddHours(-3);

        for (var i = 0; i < 20; i++)
        {
            group.Append(new MessageItemViewModel(i % 2 == 0 ? codex : null,
                $"前置历史主楼消息 #{i + 1}：用于构造可滚动的历史高度与虚拟化回收边界。\n\n- 摘要行 A\n- 摘要行 B",
                at = at.AddMinutes(1))
            { MessageId = Guid.NewGuid() });
        }

        var root = new MessageItemViewModel(codex,
            "Exia，两项追加需求已拆成独立工作，避免把凭据相关改动和正常聊天混在一起，方便独立验证和审查。",
            at = at.AddMinutes(1))
        { MessageId = Guid.NewGuid(), ReplyCount = replyCount };
        group.Append(root);

        for (var i = 0; i < 25; i++)
        {
            group.Append(new MessageItemViewModel(i % 2 == 0 ? peer : null,
                $"后续主楼消息 #{i + 1}：让聊天列表初始停在底部，主楼与大量回复位于上方历史中。\n\n```csharp\nvar row = {i};\n```",
                at = at.AddMinutes(1))
            { MessageId = Guid.NewGuid() });
        }

        group.ThreadOpener = _ => Task.CompletedTask;
        var thread = new ThreadViewModel(root, group.Name, channel, _ => []) { IsLoading = false, TimelineRoot = root };
        var replies = new List<MessageItemViewModel>(replyCount);
        var mediumMd = "这是一条较完整的合成回复，包含列表与行内代码：\n\n" +
                       "- 检查点 1：`ChatView.xaml` 内联回复列表布局与滚动\n" +
                       "- 检查点 2：`StickyRoot` 悬浮条显隐与返回原消息\n" +
                       "- 检查点 3：Markdown 富文本与气泡渲染\n\n" +
                       "```csharp\nvar sample = new[] { 1, 2, 3 };\nConsole.WriteLine(sample.Length);\n```";
        var bigMd = string.Join("\n\n", Enumerable.Range(1, 14).Select(n =>
            $"### 回复分段 {n}\n\n较长合成回复段落 {n}，模拟包含分析、日志摘录与多段说明的真实技术回复内容，含 `code_{n}` 与 @Codex 提及。"));

        for (var i = 0; i < replyCount; i++)
        {
            var author = (i % 3) switch { 0 => codex, 1 => peer, _ => null };
            var body = longReplies
                ? $"[回复 #{i + 1}/{replyCount}]\n\n{bigMd}"
                : (i % 4 == 0 ? $"[回复 #{i + 1}/{replyCount}]\n\n{bigMd}" : $"[回复 #{i + 1}/{replyCount}]\n\n{mediumMd}");
            var reply = new MessageItemViewModel(author, body, at = at.AddSeconds(20))
            {
                MessageId = Guid.NewGuid(),
                ParentMessageId = root.MessageId,
                SupportsReply = false
            };
            replies.Add(reply);
        }

        thread.Reset(new HistoryEdgeViewModel(() => Task.CompletedTask), replies);
        group.Thread = thread;
        root.IsThreadFolded = false;
        return (group, root, replies);
    }

    private static void SignalWheel(ScrollViewer viewer, bool down)
    {
        viewer.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, down ? -120 : 120)
        {
            RoutedEvent = UIElement.PreviewMouseWheelEvent
        });
    }

    private static Button? FindThreadToggle(ListBox list, MessageItemViewModel root)
    {
        if (list.ItemContainerGenerator.ContainerFromItem(root) is not FrameworkElement container) return null;
        return Descendants<Button>(container).FirstOrDefault(b =>
            b.Name == "ThreadToggle" && ReferenceEquals(b.DataContext, root));
    }

    private static void Invoke(Button button)
    {
        var peer = new ButtonAutomationPeer(button);
        ((IInvokeProvider)peer.GetPattern(PatternInterface.Invoke)).Invoke();
    }

    private static int CountVisuals(DependencyObject root)
    {
        var count = 1;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            count += CountVisuals(VisualTreeHelper.GetChild(root, i));
        return count;
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match) yield return match;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }

    private static async Task UntilAsync(Func<bool> condition, int timeoutMs)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline) throw new TimeoutException("condition timed out");
            await Task.Delay(16);
        }
    }

    private static async Task FlushAsync(DispatcherObject target, DispatcherPriority priority) =>
        await target.Dispatcher.InvokeAsync(() => { }, priority);

    private static double Percentile(List<double> values, double p)
    {
        if (values.Count == 0) return 0;
        var sorted = values.OrderBy(v => v).ToArray();
        var index = (int)Math.Ceiling(p * sorted.Length) - 1;
        return sorted[Math.Clamp(index, 0, sorted.Length - 1)];
    }

    private sealed class InstantChannel : IMessageChannel
    {
        public Task<SendOutcome> SendAsync(MessageItemViewModel message) =>
            Task.FromResult(new SendOutcome(SendState.Received, Guid.NewGuid()));
    }

    private sealed class BenchmarkChatHost(GroupViewModel group, MessageItemViewModel root) : IChatHost
    {
        public GroupViewModel? SelectedGroup => group;
        public ICommand? PopOutCommand => null;
        public ConversationSearchViewModel? Search => null;
        public bool ShowsTilesToggle => false;
        public bool IsTilesVisible => false;
        public bool IsBrowserUseEnabled => false;
        public void ToggleTiles() { }
        public Task<MessageNavigationTarget> NavigateToMessageAsync(Guid messageId, CancellationToken cancellationToken)
        {
            if (root.MessageId == messageId)
                return Task.FromResult(new MessageNavigationTarget(group, root, null, root));
            var thread = group.FindInlineThread(root.MessageId!.Value)!;
            var reply = thread.Replies.OfType<MessageItemViewModel>().First(r => r.MessageId == messageId);
            return Task.FromResult(new MessageNavigationTarget(group, reply, thread, root));
        }
    }
}
