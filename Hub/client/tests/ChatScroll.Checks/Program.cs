using System.Collections.ObjectModel;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.Behaviors;

internal static class Program
{
    [STAThread]
    private static int Main()
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        application.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/HarnessHub.Client;component/Themes/Theme.xaml"),
        });
        var list = new ListBox
        {
            Style = (Style)application.FindResource("ChatList"),
            ItemTemplate = (DataTemplate)XamlReader.Parse("""
                <DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
                    <Border Height="{Binding Height}" Padding="8" Background="AliceBlue">
                        <TextBlock Text="{Binding Label}" TextWrapping="Wrap" />
                    </Border>
                </DataTemplate>
                """),
        };
        ChatScroll.SetIsEnabled(list, true);
        var window = new Window
        {
            Width = 520,
            Height = 430,
            ShowActivated = false,
            ShowInTaskbar = false,
            Title = "ChatScroll regression checks — synthetic messages",
            Content = list,
        };
        try
        {
            var first = Messages("first", 320, 47);
            var second = Messages("second", 180, 83);
            list.ItemsSource = first;
            window.Show();
            Drain(list);
            var viewer = Find<ScrollViewer>(list) ?? throw new InvalidOperationException("Chat viewer missing");
            AssertBottom(viewer, "initial list");

            // A queued history correction must not survive an ItemsSource reset. Observe the
            // first Render callback too: eventual bottom correctness alone would miss flashing.
            viewer.ScrollToVerticalOffset(viewer.ScrollableHeight / 2);
            Drain(list);
            ChatScroll.HoldPosition(list);
            list.ItemsSource = second;
            list.ItemsSource = first;
            list.ItemsSource = second;
            AssertNextRenderAtBottom(list, viewer);
            Assert(ChatScroll.GetUnseenCount(list) == 0, "switch retained unseen count");

            // Keep history readers in place when an incoming message extends the list.
            viewer.ScrollToVerticalOffset(400);
            Drain(list);
            var before = viewer.VerticalOffset;
            Console.WriteLine($"History before append: {Describe(list, viewer)}");
            Assert(before < viewer.ScrollableHeight - 24, "history navigation stayed pinned at the end");
            Assert(ChatScroll.GetCanScrollToEnd(list) && ChatScroll.GetUnseenCount(list) == 0,
                "a history reader should be able to return to the end before any arrival");
            second.Add(new Message("incoming synthetic message", 100));
            Drain(list);
            Console.WriteLine($"History after append: {Describe(list, viewer)}");
            Assert(Math.Abs(viewer.VerticalOffset - before) < 1, "new message moved a history reader");
            Assert(ChatScroll.GetUnseenCount(list) == 1, "history reader missed new-message count");

            var anchor = VisibleAnchor(list, viewer);
            second.Insert(0, new Message("older synthetic message", 157));
            Drain(list);
            var container = list.ItemContainerGenerator.ContainerFromItem(anchor.Item) as FrameworkElement;
            Assert(container is not null, "history insertion lost visible anchor");
            var bottom = container!.TranslatePoint(default, viewer).Y + container.ActualHeight;
            Assert(Math.Abs(bottom - anchor.Bottom) < 1, "history insertion moved anchor");

            before = viewer.VerticalOffset;
            ChatScroll.ScrollToEnd(list);
            Wheel(viewer, delta: 120);
            Drain(list);
            Assert(Math.Abs(viewer.VerticalOffset - before) < 1, "reader wheel did not cancel pending jump");

            // A pane animation can request a hold before the wheel's queued ScrollViewer
            // change has reached layout. The reader's pending movement must win.
            var wheelTarget = Math.Max(0, viewer.VerticalOffset - 120);
            var wheelAnchor = VisibleAnchor(list, viewer);
            Wheel(viewer, delta: 120);
            viewer.ScrollToVerticalOffset(wheelTarget);
            ChatScroll.HoldPosition(list);
            Drain(list);
            var wheelRow = list.ItemContainerGenerator.ContainerFromItem(wheelAnchor.Item) as FrameworkElement;
            Assert(wheelRow is not null
                && wheelRow.TranslatePoint(new Point(0, wheelRow.ActualHeight), viewer).Y > wheelAnchor.Bottom + 1,
                "layout animation captured an old viewport and cancelled a pending reader scroll");

            ChatScroll.ScrollToEnd(list);
            Drain(list);
            AssertBottom(viewer, "jump to new messages");
            Assert(!ChatScroll.GetCanScrollToEnd(list), "jump action remained visible at the end");
            Assert(ChatScroll.GetUnseenCount(list) == 0, "jump did not clear unseen count");
            Wheel(viewer, delta: -120);
            second.Add(new Message("synthetic tall final message", 230));
            Drain(list);
            AssertBottom(viewer, "pinned append");
            window.Height = 340;
            Drain(list);
            AssertBottom(viewer, "viewport resize");

            var shortChat = new ObservableCollection<Message> { new("short synthetic message", 40) };
            list.ItemsSource = shortChat;
            Drain(list);
            Assert(viewer.ScrollableHeight == 0, "short-chat fixture must fit without scrolling");
            Wheel(viewer, delta: 120);
            for (var index = 0; index < 10; index++)
            {
                shortChat.Add(new Message($"short-chat synthetic append {index}", 55));
                Drain(list);
                AssertBottom(viewer, "append after an upward no-op wheel in a short chat");
                Assert(ChatScroll.GetUnseenCount(list) == 0, "upward no-op wheel in a short chat generated unseen messages");
            }

            Assert(viewer.ScrollableHeight > 0, "short-chat appends must grow beyond the viewport");

            ChatScroll.HoldPosition(list);
            window.Content = null;
            Drain(list);
            list.ItemsSource = first;
            window.Content = list;
            Drain(list);
            viewer = Find<ScrollViewer>(list) ?? throw new InvalidOperationException("Reloaded viewer missing");
            AssertBottom(viewer, "unload/reload");
            CheckMessageReveal(list, viewer);
            CheckContentUpdate(list, viewer);
            CheckContentSettleBeforeRender(application);
            CheckUnseenVisibilityDismissal(list, viewer);
            CardExpansionChecks.Run();
            Console.WriteLine("PASS: message reveal over pending follow/hold, tall target geometry, cancellation/wheel; rapid source reset before render, stale history cancellation, history anchoring, unread count, unseen visibility dismissal with trailing blank space, pinned append/resize, short-chat no-op wheel and reload");
            return 0;
        }
        finally
        {
            window.Close();
            application.Shutdown();
        }
    }

    private static void CheckMessageReveal(ListBox list, ScrollViewer viewer)
    {
        var history = Messages("reveal", 90, 70);
        history[4] = new Message("fixed very tall history target", 1800);
        list.ItemsSource = history;
        Drain(list);
        viewer.ScrollToVerticalOffset(viewer.ScrollableHeight / 2);
        Drain(list);
        ChatScroll.HoldPosition(list);
        ChatScroll.ScrollToEnd(list);
        Complete(ChatScroll.ScrollToItemAsync(list, history[4], CancellationToken.None, () => true), list);
        Drain(list);
        AssertTargetStart(list, viewer, history[4]);
        history.Add(new Message("fixed incoming after reveal", 140));
        Drain(list);
        AssertTargetStart(list, viewer, history[4]);
        Assert(viewer.ScrollableHeight - viewer.VerticalOffset > 100, "revealed history followed incoming message to bottom");

        // Also cancel a pending history anchor directly, without an intervening bottom request.
        viewer.ScrollToVerticalOffset(viewer.ScrollableHeight / 2);
        Drain(list);
        ChatScroll.HoldPosition(list);
        Complete(ChatScroll.ScrollToItemAsync(list, history[4], CancellationToken.None, () => true), list);
        Drain(list);
        AssertTargetStart(list, viewer, history[4]);

        foreach (var wheel in new[] { false, true })
        {
            ChatScroll.ScrollToEnd(list);
            Drain(list);
            using var cancellation = new CancellationTokenSource();
            var reveal = ChatScroll.ScrollToItemAsync(list, history[4], cancellation.Token, () => true);
            if (wheel) Wheel(viewer, 120);
            else cancellation.Cancel();
            try { Complete(reveal, list); throw new InvalidOperationException("cancelled reveal completed successfully"); }
            catch (OperationCanceledException) { }
            viewer.ScrollToVerticalOffset(viewer.ScrollableHeight / 2);
            Drain(list);
            var selectedOffset = viewer.VerticalOffset;
            Drain(list);
            Assert(Math.Abs(viewer.VerticalOffset - selectedOffset) < 1, "stale reveal callback moved the reader after cancellation/wheel");
        }

        // The operation begins before an asynchronous navigation query. A wheel during that read
        // must still cancel the later realization instead of letting it acquire a fresh operation.
        var queryCanceled = false;
        using (var navigation = ChatScroll.HoldNavigation(list, () => queryCanceled = true))
        {
            Wheel(viewer, 120);
            Assert(queryCanceled, "reader input did not cancel the pending navigation query");
            try
            {
                Complete(ChatScroll.ScrollToElementAsync(list, history[4], null, CancellationToken.None, () => true, navigation: navigation), list);
                throw new InvalidOperationException("navigation revived after input canceled its history-read phase");
            }
            catch (OperationCanceledException) { }
        }
    }

    private static void AssertTargetStart(ListBox list, ScrollViewer viewer, object item)
    {
        var container = list.ItemContainerGenerator.ContainerFromItem(item) as FrameworkElement;
        Assert(container is not null, "reveal did not realize the target container");
        var top = container!.TranslatePoint(default, viewer).Y;
        Assert(top >= -1 && top + 32 <= viewer.ViewportHeight + 1, "the start of a very tall history item is not fully visible");
    }

    private static void CheckUnseenVisibilityDismissal(ListBox list, ScrollViewer viewer)
    {
        var savedTemplate = list.ItemTemplate;
        list.ItemTemplate = (DataTemplate)XamlReader.Parse("""
            <DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                          xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
                <StackPanel>
                    <Border x:Name="Bubble" Height="{Binding Height}" Padding="8" Background="AliceBlue">
                        <TextBlock Text="{Binding Label}" TextWrapping="Wrap" />
                    </Border>
                    <Border Height="{Binding BottomBlank}" Background="Transparent" />
                </StackPanel>
            </DataTemplate>
            """);
        try
        {
            var messages = new ObservableCollection<Message>(Enumerable.Range(0, 60).Select(index => new Message($"unseen-visible {index}", 48)));
            list.ItemsSource = messages;
            Drain(list);
            AssertBottom(viewer, "padded unseen baseline");

            // 1. Wheel down to reveal the last bubble while leaving trailing blank space (> BottomTolerance = 24).
            viewer.ScrollToVerticalOffset(300);
            Drain(list);
            RenderTurn(list);
            messages.Add(new Message("last-wheel-msg", 48, BottomBlank: 120));
            Drain(list);
            Assert(ChatScroll.GetUnseenCount(list) == 1, "wheel fixture failed to accumulate unseen count");

            // Stopping well above the last message (leaving > 168 DIPs = 48-DIP bubble + 120-DIP trailing blank offscreen) keeps unseen=1.
            Wheel(viewer, -120);
            viewer.ScrollToVerticalOffset(Math.Max(0, viewer.ScrollableHeight - 420));
            Drain(list);
            RenderTurn(list);
            Assert(viewer.ScrollableHeight - viewer.VerticalOffset > 200 && ChatScroll.GetUnseenCount(list) == 1,
                $"unseen cleared too early before last bubble entered viewport (remaining={viewer.ScrollableHeight - viewer.VerticalOffset:F1}, unseen={ChatScroll.GetUnseenCount(list)})");

            // Scrolling until the last bubble enters the viewport while 88 DIPs of blank margin remain below clears unseen=0.
            Wheel(viewer, -120);
            viewer.ScrollToVerticalOffset(Math.Max(0, viewer.ScrollableHeight - 88));
            Drain(list);
            RenderTurn(list);
            Assert(viewer.ScrollableHeight - viewer.VerticalOffset > 60 && ChatScroll.GetUnseenCount(list) == 0,
                $"wheel reveal with trailing blank space left remaining={viewer.ScrollableHeight - viewer.VerticalOffset:F1}, unseen={ChatScroll.GetUnseenCount(list)}");
            Assert(ChatScroll.GetCanScrollToEnd(list), "revealing the last bubble also hid the jump action above the end");

            // 2. ScrollBar interaction revealing the last bubble (with trailing blank space) clears unseen count.
            messages = new ObservableCollection<Message>(Enumerable.Range(0, 60).Select(index => new Message($"unseen-scrollbar {index}", 48)));
            list.ItemsSource = messages;
            Drain(list);
            viewer.ScrollToVerticalOffset(200);
            Drain(list);
            RenderTurn(list);
            messages.Add(new Message("last-scrollbar-msg", 48, BottomBlank: 120));
            Drain(list);
            Assert(ChatScroll.GetUnseenCount(list) == 1, "scrollbar fixture missed unseen count");

            var bar = DescendantScrollBar(list)!;
            bar.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
            {
                RoutedEvent = UIElement.PreviewMouseLeftButtonDownEvent
            });
            viewer.ScrollToVerticalOffset(Math.Max(0, viewer.ScrollableHeight - 88));
            Drain(list);
            RenderTurn(list);
            Assert(viewer.ScrollableHeight - viewer.VerticalOffset > 60 && ChatScroll.GetUnseenCount(list) == 0,
                $"scrollbar reveal left remaining={viewer.ScrollableHeight - viewer.VerticalOffset:F1}, unseen={ChatScroll.GetUnseenCount(list)}");

            // 3. End key clears unseen count once settled at end.
            messages = new ObservableCollection<Message>(Enumerable.Range(0, 60).Select(index => new Message($"unseen-end {index}", 48)));
            list.ItemsSource = messages;
            Drain(list);
            viewer.ScrollToVerticalOffset(200);
            Drain(list);
            RenderTurn(list);
            messages.Add(new Message("last-end-msg", 48, BottomBlank: 120));
            Drain(list);
            Assert(ChatScroll.GetUnseenCount(list) == 1, "end-key fixture missed unseen count");

            var source = PresentationSource.FromVisual(list);
            if (source is not null)
            {
                list.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, Environment.TickCount, Key.End)
                {
                    RoutedEvent = UIElement.PreviewKeyDownEvent
                });
            }
            viewer.ScrollToEnd();
            Drain(list);
            RenderTurn(list);
            Assert(ChatScroll.GetUnseenCount(list) == 0,
                $"End key reveal left unseen count={ChatScroll.GetUnseenCount(list)}");

            // 4. Tall final message clears unseen count once its top content enters viewport (without full scroll to bottom).
            messages = new ObservableCollection<Message>(Enumerable.Range(0, 60).Select(index => new Message($"unseen-tall {index}", 48)));
            list.ItemsSource = messages;
            Drain(list);
            viewer.ScrollToVerticalOffset(200);
            Drain(list);
            RenderTurn(list);
            messages.Add(new Message("very-tall-last", 900));
            Drain(list);
            Assert(ChatScroll.GetUnseenCount(list) == 1, "tall final message did not count as unseen while offscreen");

            var tallEntryOffset = Math.Max(0, Math.Min(viewer.ScrollableHeight - 30, 60 * 48 - viewer.ViewportHeight + 20));
            viewer.ScrollToVerticalOffset(tallEntryOffset);
            Drain(list);
            RenderTurn(list);
            Assert(viewer.ScrollableHeight - viewer.VerticalOffset > 100 && ChatScroll.GetUnseenCount(list) == 0,
                $"tall final message visible in viewport still left remaining={viewer.ScrollableHeight - viewer.VerticalOffset:F1}, unseen={ChatScroll.GetUnseenCount(list)}");
        }
        finally
        {
            list.ItemTemplate = savedTemplate;
            Drain(list);
        }
    }

    private static ScrollBar? DescendantScrollBar(DependencyObject root)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is ScrollBar { Orientation: Orientation.Vertical } bar) return bar;
            if (DescendantScrollBar(child) is { } nested) return nested;
        }
        return null;
    }

    private static void CheckContentUpdate(ListBox list, ScrollViewer viewer)
    {
        Border SizedBody(DependencyObject parent)
        {
            for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
            {
                var child = VisualTreeHelper.GetChild(parent, index);
                if (child is Border { Height: > 0 } border && double.IsFinite(border.Height)) return border;
                try { return SizedBody(child); }
                catch (InvalidOperationException) { }
            }
            throw new InvalidOperationException("Synthetic renderer body missing");
        }
        ChatScroll.ScrollToEnd(list);
        Drain(list);
        var finalRow = (FrameworkElement)list.ItemContainerGenerator.ContainerFromIndex(list.Items.Count - 1);
        var body = SizedBody(finalRow);
        using (ChatScroll.HoldContentUpdate(body)) body.Height += 460;
        RenderTurn(list);
        AssertBottom(viewer, "pinned renderer append");

        // Reader input precedes ScrollViewer's deferred Home layout. A NEW renderer append
        // in that gap must not capture the old end row and anchor the viewport back to it.
        list.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(list), Environment.TickCount, Key.Home)
            { RoutedEvent = Keyboard.PreviewKeyDownEvent });
        using (ChatScroll.HoldContentUpdate(body))
        {
            viewer.ScrollToTop();
            body.Height += 320;
        }
        RenderTurn(list);
        Assert(viewer.VerticalOffset <= 1, "a renderer hold captured after Home restored the old end viewport before the requested scroll applied");
        RenderTurn(list);

        viewer.ScrollToVerticalOffset(650);
        RenderTurn(list);
        var anchor = VisibleAnchor(list, viewer).Item;
        var anchorRow = (FrameworkElement)list.ItemContainerGenerator.ContainerFromItem(anchor);
        var previousTop = anchorRow.TranslatePoint(default, viewer).Y;
        body = SizedBody(anchorRow);
        using (ChatScroll.HoldContentUpdate(body)) body.Height += 540;
        for (var attempt = 0; attempt < 6; attempt++)
        {
            RenderTurn(list);
            if (attempt > 0 && Math.Abs(anchorRow.TranslatePoint(default, viewer).Y - previousTop) < 1) break;
        }
        Assert(Math.Abs(anchorRow.TranslatePoint(default, viewer).Y - previousTop) < 1,
            "renderer append moved the history reader's top anchor");
        var contentUpdate = ChatScroll.HoldContentUpdate(body);
        body.Height += 240;
        Wheel(viewer, 120);
        contentUpdate.Dispose();
        RenderTurn(list);
        var chosen = viewer.VerticalOffset;
        RenderTurn(list);
        Assert(Math.Abs(viewer.VerticalOffset - chosen) < 1 && viewer.ScrollableHeight - chosen > 100,
            "a stale renderer anchor revived after wheel input or enabled bottom follow");
        Console.WriteLine("PASS: ChatScroll settle preserves anchor and offset");
    }

    private static void CheckContentSettleBeforeRender(Application application)
    {
        var list = new ListBox
        {
            Style = (Style)application.FindResource("ChatList"),
            ItemTemplate = (DataTemplate)XamlReader.Parse("""
                <DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
                    <Border Height="{Binding Height}" Padding="8" Background="AliceBlue">
                        <TextBlock Text="{Binding Label}" TextWrapping="Wrap" />
                    </Border>
                </DataTemplate>
                """),
        };
        ChatScroll.SetIsEnabled(list, true);
        var window = new Window
        {
            Width = 520,
            Height = 430,
            ShowActivated = false,
            ShowInTaskbar = false,
            Title = "ChatScroll progressive settle before render check",
            Content = list,
        };
        try
        {
            var items = Messages("settle", 40, 100);
            list.ItemsSource = items;
            window.Show();
            Drain(list);
            var viewer = Find<ScrollViewer>(list) ?? throw new InvalidOperationException("Settle check viewer missing");
            viewer.ScrollToVerticalOffset(600);
            Drain(list);

            var anchor = VisibleAnchor(list, viewer).Item;
            var anchorIndex = items.IndexOf((Message)anchor);
            Assert(anchorIndex >= 1, "expected non-zero visible anchor index");
            var anchorRow = (FrameworkElement)(list.ItemContainerGenerator.ContainerFromIndex(anchorIndex)
                ?? throw new InvalidOperationException("visible anchor row not realized"));
            var anchorBody = Find<Border>(anchorRow) ?? throw new InvalidOperationException("anchor body border missing");
            var previousTop = anchorRow.TranslatePoint(default, viewer).Y;
            var beforeOffset = viewer.VerticalOffset;

            var callbackDrifts = new List<double>();
            var callbackOffsets = new List<double>();
            var callbackAnchorValid = new List<bool>();
            TimeSpan? lastRenderingTime = null;
            var frame = new DispatcherFrame();
            EventHandler renderHandler = (_, args) =>
            {
                if (args is not RenderingEventArgs rendering || lastRenderingTime == rendering.RenderingTime) return;
                lastRenderingTime = rendering.RenderingTime;
                var currentContainer = list.ItemContainerGenerator.ContainerFromItem(anchor) as FrameworkElement;
                callbackAnchorValid.Add(ReferenceEquals(currentContainer, anchorRow)
                    && ReferenceEquals(anchorRow.DataContext, anchor)
                    && list.IsAncestorOf(anchorRow)
                    && anchorRow.IsVisible);
                callbackDrifts.Add(anchorRow.TranslatePoint(default, viewer).Y - previousTop);
                callbackOffsets.Add(viewer.VerticalOffset);
                if (callbackDrifts.Count >= 3) frame.Continue = false;
                else list.InvalidateVisual();
            };
            var timeout = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(5) };
            timeout.Tick += (_, _) => frame.Continue = false;
            CompositionTarget.Rendering += renderHandler;
            try
            {
                // Reproduce layout-time extent growth accompanied by a pre-settle scroll offset shift
                // (as observed on tall rich rows in long chat) and verify the first distinct RenderingTime callback is already settled.
                using (ChatScroll.HoldContentUpdate(anchorBody))
                {
                    anchorBody.Height += 420;
                    viewer.ScrollToVerticalOffset(beforeOffset + 320);
                }
                timeout.Start();
                list.InvalidateVisual();
                Dispatcher.PushFrame(frame);
            }
            finally
            {
                timeout.Stop();
                CompositionTarget.Rendering -= renderHandler;
            }

            Console.WriteLine($"Content settle anchor drift per distinct RenderingTime callback: {string.Join(", ", callbackDrifts.Select(d => d.ToString("F2")))} (offsets: {string.Join(", ", callbackOffsets.Select(o => o.ToString("F1")))}; expected={beforeOffset:F1}; sameAnchor={callbackAnchorValid.Count(valid => valid)}/{callbackAnchorValid.Count})");
            Assert(callbackDrifts.Count == 3, "three distinct RenderingTime callbacks were not observed after content update");
            Assert(callbackAnchorValid.All(valid => valid), "anchor identity was not preserved across distinct RenderingTime callbacks");
            Assert(callbackDrifts.All(drift => Math.Abs(drift) < 1) && callbackOffsets.All(off => Math.Abs(off - beforeOffset) < 1),
                $"a distinct RenderingTime callback observed un-settled anchor/offset before settle: drifts=[{string.Join(", ", callbackDrifts.Select(d => d.ToString("F2")))}], offsets=[{string.Join(", ", callbackOffsets.Select(o => o.ToString("F1")))}] (expected={beforeOffset:F1})");

            // Also verify a no-layout HoldContentUpdate scope does not strand held=true via the Rendering fallback.
            using (ChatScroll.HoldContentUpdate(anchorBody)) { }
            RenderTurn(list);
            var holdState = typeof(ChatScroll).GetField("StateProperty", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null) as DependencyProperty;
            var stateObj = list.GetValue(holdState!);
            var heldAfterNoOp = (bool)stateObj!.GetType().GetField("held", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(stateObj)!;
            Assert(!heldAfterNoOp, "no-layout HoldContentUpdate stranded held=true");
            Console.WriteLine("PASS: progressive content settle anchor preserved on first distinct RenderingTime callback");
        }
        finally
        {
            window.Close();
        }
    }

    private static void Complete(Task task, FrameworkElement element)
    {
        var frame = new DispatcherFrame();
        var timeout = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(8) };
        timeout.Tick += (_, _) => frame.Continue = false;
        _ = task.ContinueWith(_ => element.Dispatcher.BeginInvoke(new Action(() => frame.Continue = false)), TaskScheduler.Default);
        timeout.Start();
        try { if (!task.IsCompleted) Dispatcher.PushFrame(frame); }
        finally { timeout.Stop(); }
        Assert(task.IsCompleted, "message reveal did not complete within eight seconds");
        task.GetAwaiter().GetResult();
    }

    private static void RenderTurn(FrameworkElement element)
    {
        var rendered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler? handler = null;
        handler = (_, _) =>
        {
            CompositionTarget.Rendering -= handler;
            element.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => rendered.TrySetResult());
        };
        CompositionTarget.Rendering += handler;
        try { element.InvalidateVisual(); Complete(rendered.Task, element); }
        finally { CompositionTarget.Rendering -= handler; }
    }

    private static ObservableCollection<Message> Messages(string prefix, int count, int height) =>
        new(Enumerable.Range(0, count).Select(index => new Message($"{prefix} synthetic message {index}", height + index % 5 * 29)));

    private static void Wheel(ScrollViewer viewer, int delta) => viewer.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, delta)
    {
        RoutedEvent = UIElement.PreviewMouseWheelEvent,
    });

    private static string Describe(ListBox list, ScrollViewer viewer)
    {
        var property = (DependencyProperty)typeof(ChatScroll).GetField("StateProperty", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        var state = list.GetValue(property);
        var pinned = state.GetType().GetField("atBottom", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(state);
        return $"offset={viewer.VerticalOffset:F2}, extent={viewer.ExtentHeight:F2}, viewport={viewer.ViewportHeight:F2}, atBottom={pinned}, unseen={ChatScroll.GetUnseenCount(list)}";
    }

    private static void AssertNextRenderAtBottom(ListBox list, ScrollViewer viewer)
    {
        var frame = new DispatcherFrame();
        var remainingByFrame = new List<double>();
        EventHandler handler = (_, _) =>
        {
            remainingByFrame.Add(viewer.ScrollableHeight - viewer.VerticalOffset);
            if (remainingByFrame.Count == 3)
            {
                frame.Continue = false;
            }
            else
            {
                list.InvalidateVisual();
            }
        };
        var timeout = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(5),
        };
        timeout.Tick += (_, _) => frame.Continue = false;
        CompositionTarget.Rendering += handler;
        try
        {
            timeout.Start();
            list.InvalidateVisual();
            Dispatcher.PushFrame(frame);
        }
        finally
        {
            timeout.Stop();
            CompositionTarget.Rendering -= handler;
        }

        Assert(remainingByFrame.Count == 3, "three render frames were not observed after conversation switch");
        Console.WriteLine($"Source switch pixels from end per rendered frame: {string.Join(", ", remainingByFrame.Select(value => value.ToString("F2")))}");
        Assert(remainingByFrame.All(value => value < 1), "a rendered frame after source switch showed an old offset");
        Drain(list);
        AssertBottom(viewer, "settled source switch");
    }

    private static (object Item, double Bottom) VisibleAnchor(ListBox list, ScrollViewer viewer)
    {
        for (var index = 0; index < list.Items.Count; index++)
        {
            if (list.ItemContainerGenerator.ContainerFromIndex(index) is FrameworkElement container)
            {
                var top = container.TranslatePoint(default, viewer).Y;
                var bottom = top + container.ActualHeight;
                if (bottom > 0 && top < viewer.ViewportHeight)
                {
                    return (list.Items[index], bottom);
                }
            }
        }

        throw new InvalidOperationException("No visible synthetic message");
    }

    private static void Drain(FrameworkElement element)
    {
        for (var pass = 0; pass < 3; pass++)
        {
            element.UpdateLayout();
            element.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        }
    }

    private static T? Find<T>(DependencyObject element) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(element); index++)
        {
            var child = VisualTreeHelper.GetChild(element, index);
            if (child is T match)
            {
                return match;
            }

            if (Find<T>(child) is { } nested)
            {
                return nested;
            }
        }

        return null;
    }

    private static void AssertBottom(ScrollViewer viewer, string scenario) =>
        Assert(viewer.ScrollableHeight - viewer.VerticalOffset < 1, $"{scenario}: final message is not at the bottom");

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    public sealed record Message(string Label, double Height, double BottomBlank = 0);
}
